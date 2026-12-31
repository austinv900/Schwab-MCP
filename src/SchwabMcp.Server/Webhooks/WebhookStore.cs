using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Storage;

namespace SchwabMcp.Server.Webhooks;

public sealed record Webhook(string Id, string UserId, string Url, string Secret, string[] Events, DateTimeOffset Created, DateTimeOffset? LastAttempt, string? LastResult, IReadOnlyDictionary<string, string> Headers)
{
    public override string ToString() => nameof(Webhook); // the address, secret and headers are private
    public bool Wants(string type) => Events.Contains(type);
    public bool WantsOrders => Events.Any(e => e.StartsWith("order.", StringComparison.Ordinal));
}

/// <summary>Something that happened. The text is for people, the data for programs.</summary>
public sealed record WebhookEvent(string Type, string Text, object? Data);
public sealed record Delivery(long Id, string WebhookId, string EventId, string Body, int Attempts);

public static class WebhookEvents
{
    public static readonly (string Name, string When)[] All =
    [
        ("order.placed", "an order was accepted, wherever it was placed"), ("order.partially_filled", "part of an order was filled"), ("order.filled", "an order was filled completely"),
        ("order.canceled", "an order was canceled"), ("order.rejected", "an order was rejected"), ("order.expired", "an order expired"), ("order.replaced", "an order was replaced by a changed one"),
        ("alert.triggered", "an alert from create_alert triggered"), ("login.ending", "the Schwab login ends within a day"), ("login.ended", "the Schwab login ended, so orders and alerts are no longer watched"),
    ];

    /// <summary>Accepts names, groups such as order.* and * for everything.</summary>
    public static string[] Parse(string[]? names)
    {
        var known = All.Select(e => e.Name).ToArray();
        var result = new List<string>();
        foreach (var name in (names ?? []).Select(n => (n ?? "").Trim().ToLowerInvariant()))
        {
            var found = name == "*" ? known : name.EndsWith(".*", StringComparison.Ordinal) ? [.. known.Where(k => k.StartsWith(name[..^1], StringComparison.Ordinal))] : known.Where(k => k == name).ToArray();
            if (found.Length == 0) throw new ArgumentException($"'{name}' is not an event. Use any of: {string.Join(", ", known)}, order.* or *.");
            result.AddRange(found);
        }
        return result.Count == 0 ? throw new ArgumentException($"Name at least one event: {string.Join(", ", known)}, order.* or *.") : [.. result.Distinct()];
    }
}

/// <summary>Extra headers for a bot that expects its own login, such as a bearer token.</summary>
public static partial class WebhookHeaders
{
    private const int MaxCount = 10, MaxLength = 4000;
    // These describe the message itself. Changing them could break it, or hide where it goes.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "Host", "Connection", "Transfer-Encoding", "Upgrade", "TE", "Trailer", "Expect", "Keep-Alive" };

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,100}\z")]
    private static partial System.Text.RegularExpressions.Regex Name();

    // Errors name the header but never repeat its value.
    public static Dictionary<string, string> Check(Dictionary<string, string>? headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers?.Count > MaxCount) throw new ArgumentException($"A webhook can have at most {MaxCount} headers.");
        foreach (var (name, value) in headers ?? [])
        {
            if (!Name().IsMatch(name)) throw new ArgumentException("A header name can only have letters, digits and dashes, like Authorization.");
            if (Reserved.Contains(name) || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("webhook-", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"The header '{name}' is set by this server.");
            var v = value?.Trim(' ') ?? "";
            if (v.Length is 0 or > MaxLength || v.Any(c => c is < ' ' or > '~')) throw new ArgumentException($"The value of '{name}' must be plain text of 1 to {MaxLength} characters on one line.");
            if (!result.TryAdd(name, v)) throw new ArgumentException($"The header '{name}' is given twice.");
        }
        return result;
    }
}

/// <summary>Registered webhooks and the messages waiting for them. Messages are stored first, so a restart doesn't lose any.</summary>
public sealed class WebhookStore(Database db, Sealer sealer, TimeProvider time)
{
    public const int MaxPerUser = 10;
    public static readonly TimeSpan[] RetryAfter =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6), TimeSpan.FromHours(12)];
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private const string Columns = "SELECT id, user_id, target, events, created, last_attempt, last_result FROM webhooks ";

    private sealed record Target(string Url, string Secret, Dictionary<string, string>? Headers);
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();
    private static string Purpose(string id) => "webhook/" + id;

    // A different encryption key makes the address unreadable, and the webhook unusable.
    private Webhook? Map(SqliteDataReader r) => sealer.Open<Target>(r.GetString(2), Purpose(r.GetString(0))) is { } t
        ? new(r.GetString(0), r.GetString(1), t.Url, t.Secret, r.GetString(3).Split(' '), r.Time(4), r.TimeOrNull(5), r.Text(6), t.Headers ?? []) : null;

    public List<Webhook> List(string userId) => [.. db.Query(Columns + "WHERE user_id = $u ORDER BY created, id", Map, ("$u", userId)).OfType<Webhook>()];
    public List<Webhook> All() => [.. db.Query(Columns, Map).OfType<Webhook>()];

    /// <summary>Registering an address again replaces its events, headers and secret, so a bot can simply register at every start.</summary>
    public Webhook Save(string userId, string url, string[] events, Dictionary<string, string>? headers = null)
    {
        var mine = List(userId);
        var old = mine.FirstOrDefault(w => w.Url == url);
        if (old is null && mine.Count >= MaxPerUser) throw new ArgumentException($"You already have {MaxPerUser} webhooks. Delete one first.");
        var id = old?.Id ?? "wh_" + Guid.NewGuid().ToString("N");
        var hook = new Webhook(id, userId, url, "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), events, old?.Created ?? time.GetUtcNow(), old?.LastAttempt, old?.LastResult, headers ?? []);
        db.Execute(
            """
            INSERT INTO webhooks (id, user_id, target, events, created) VALUES ($id, $u, $t, $e, $now)
            ON CONFLICT (id) DO UPDATE SET target = $t, events = $e
            """, ("$id", id), ("$u", userId), ("$t", sealer.Seal(new Target(url, hook.Secret, headers), Purpose(id))), ("$e", string.Join(' ', events)), ("$now", Now));
        return hook;
    }

    public bool Delete(string userId, string id)
    {
        if (db.Execute("DELETE FROM webhooks WHERE user_id = $u AND id = $id", ("$u", userId), ("$id", id)) == 0) return false;
        db.Execute("DELETE FROM deliveries WHERE webhook_id = $id", ("$id", id));
        return true;
    }

    // ---------- Messages ----------

    public (string Id, string Body) Compose(WebhookEvent e)
    {
        var id = "evt_" + Guid.NewGuid().ToString("N");
        // Slack shows "text" and Discord shows "content".
        return (id, JsonSerializer.Serialize(new { id, type = e.Type, time = time.GetUtcNow(), text = e.Text, content = e.Text, data = e.Data }, Json));
    }

    /// <summary>Queues events for every webhook of this user that wants them. Saves other changes in the same transaction, so neither can happen alone.</summary>
    public void Publish(string userId, IReadOnlyCollection<WebhookEvent> events, params IEnumerable<Statement> alongside)
    {
        var hooks = events.Count == 0 ? [] : List(userId);
        var statements = alongside.ToList();
        foreach (var e in events)
        {
            var (id, body) = Compose(e);
            statements.AddRange(hooks.Where(h => h.Wants(e.Type)).Select(h => new Statement(
                "INSERT INTO deliveries (webhook_id, user_id, event_id, body, created, next_attempt) VALUES ($w, $u, $e, $b, $now, $now)", ("$w", h.Id), ("$u", userId), ("$e", id), ("$b", body), ("$now", Now))));
        }
        db.Transact(statements);
    }

    public List<Delivery> Due() => db.Query("SELECT CAST(id AS TEXT), webhook_id, event_id, body, CAST(attempts AS TEXT) FROM deliveries WHERE next_attempt <= $now ORDER BY id LIMIT 200",
        r => new Delivery(long.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), int.Parse(r.GetString(4))), ("$now", Now));

    public int Waiting(string webhookId) => db.Query("SELECT 1 FROM deliveries WHERE webhook_id = $id", _ => 1, ("$id", webhookId)).Count;

    public void Record(string webhookId, string result) => db.Execute("UPDATE webhooks SET last_attempt = $now, last_result = $r WHERE id = $id", ("$now", Now), ("$r", result), ("$id", webhookId));

    /// <summary>Removes a delivered message, or plans the next attempt. False means it was given up.</summary>
    public bool Finish(Delivery d, bool delivered)
    {
        if (delivered || d.Attempts >= RetryAfter.Length)
        {
            db.Execute("DELETE FROM deliveries WHERE id = $id", ("$id", d.Id));
            return delivered;
        }
        db.Execute("UPDATE deliveries SET attempts = attempts + 1, next_attempt = $next WHERE id = $id", ("$next", Now + (long)RetryAfter[d.Attempts].TotalSeconds), ("$id", d.Id));
        return true;
    }
}
