using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Storage;
using SchwabMcp.Server.Trading;

namespace SchwabMcp.Server.Webhooks;

/// <summary>
/// Compares orders at Schwab with what was seen before, for users with a webhook. Asking again is slower than Schwab's live stream,
/// but nothing is lost while a connection is down or this server restarts.
/// </summary>
public sealed class OrderWatcher(WebhookStore webhooks, Database db, ConnectionStore connections, SchwabHttp http, AccountCache accounts, ServerOptions options, TimeProvider time, ILogger<OrderWatcher> logger) : BackgroundService
{
    private sealed record Seen(string OrderId, string Status, decimal Filled, DateTimeOffset Entered);
    private sealed record Current(JsonObject Order, string OrderId, string Status, decimal Filled, DateTimeOffset Entered, bool IsExit);

    /// <summary>Good-till-canceled orders last at most 180 days.</summary>
    private static readonly TimeSpan FirstLook = TimeSpan.FromDays(190), Overlap = TimeSpan.FromDays(1), Longest = TimeSpan.FromDays(364);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(options.OrderCheckInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await CheckAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Checking orders failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Notes the current orders before saving the webhook, so every later change is reported and nothing older is.</summary>
    public async Task<Webhook> RegisterAsync(string userId, string url, string[] events, Dictionary<string, string> headers, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (events.Any(e => e.StartsWith("order.", StringComparison.Ordinal)) && Since(userId) is null) await CompareAsync(userId, null, ct);
            return webhooks.Save(userId, url, events, headers);
        }
        finally { gate.Release(); }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        var watched = db.Query("SELECT user_id FROM order_watch", r => r.GetString(0));
        var hooks = webhooks.All().ToLookup(h => h.UserId);
        await Parallel.ForEachAsync(watched.Union(hooks.Select(h => h.Key)), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (userId, token) =>
        {
            var gate = _gates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token);
            try
            {
                CheckLogin(userId);
                // Read again: a webhook may have been added or removed while waiting.
                if (!webhooks.List(userId).Any(h => h.WantsOrders)) Forget(userId);
                else if (connections.IsLoginLive(userId)) await CompareAsync(userId, Since(userId), token);
            }
            catch (SchwabApiException ex) { logger.LogInformation("Orders of user {User} could not be checked: {Reason}", userId, ex.Message); }
            // One user's trouble must not stop the others.
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Orders of user {User} could not be checked", userId); }
            finally { gate.Release(); }
        });
    }

    // ---------- Orders ----------

    private DateTimeOffset? Since(string userId) => db.Single("SELECT since FROM order_watch WHERE user_id = $u", r => (object)r.Time(0), ("$u", userId)) as DateTimeOffset?;

    private void Forget(string userId) => db.Transact(
    [
        new("DELETE FROM order_watch WHERE user_id = $u", ("$u", userId)), new("DELETE FROM order_states WHERE user_id = $u", ("$u", userId)),
    ]);

    private async Task CompareAsync(string userId, DateTimeOffset? since, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var from = since ?? now - FirstLook;
        if (now - from > Longest) from = now - Longest; // the most Schwab returns
        var api = new SchwabApi(http, new SignedInUser(userId, [Scopes.Read]), accounts);
        // Schwab may round the start, and an older order must not look like a new one.
        var orders = (await api.GetOrdersAsync(null, from, now.AddMinutes(1), ct)).SelectMany(o => Flatten(o, Entered(o) ?? now, false)).Where(o => o.Entered >= from).DistinctBy(o => o.OrderId).ToList();
        var before = db.Query("SELECT order_id, status, filled, entered FROM order_states WHERE user_id = $u", r => new Seen(r.GetString(0), r.GetString(1), decimal.Parse(r.GetString(2), CultureInfo.InvariantCulture), r.Time(3)), ("$u", userId)).ToDictionary(s => s.OrderId);

        var events = since is null ? [] : orders.SelectMany(o => Changes(before.GetValueOrDefault(o.OrderId), o)).ToList();
        // Look back far enough to see every order that is still open, and a day more for anything new.
        var start = orders.Where(o => OrderViews.IsOpen(o.Status)).Select(o => o.Entered).Append(now - Overlap).Min();
        var changes = orders.Where(o => o.Entered >= start && (!before.TryGetValue(o.OrderId, out var b) || b.Status != o.Status || b.Filled != o.Filled)).Select(o => new Statement(
            "INSERT INTO order_states (user_id, order_id, status, filled, entered) VALUES ($u, $o, $s, $f, $e) ON CONFLICT (user_id, order_id) DO UPDATE SET status = $s, filled = $f",
            ("$u", userId), ("$o", o.OrderId), ("$s", o.Status), ("$f", o.Filled.ToString(CultureInfo.InvariantCulture)), ("$e", o.Entered.ToUnixTimeSeconds())));
        webhooks.Publish(userId, events,
        [
            .. changes, new("DELETE FROM order_states WHERE user_id = $u AND entered < $s", ("$u", userId), ("$s", start.ToUnixTimeSeconds())),
            new("INSERT INTO order_watch (user_id, since) VALUES ($u, $s) ON CONFLICT (user_id) DO UPDATE SET since = $s", ("$u", userId), ("$s", start.ToUnixTimeSeconds())),
        ]);
    }

    // Whole seconds, as stored.
    private static DateTimeOffset? Entered(JsonObject o) =>
        DateTimeOffset.TryParse(o.Str("enteredTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? DateTimeOffset.FromUnixTimeSeconds(t.ToUnixTimeSeconds()) : null;

    /// <summary>An order and its exits. Exits count as entered with the order they belong to, because Schwab lists them there.</summary>
    private static IEnumerable<Current> Flatten(JsonObject o, DateTimeOffset entered, bool isExit)
    {
        if (o.Str("orderId") is { } id && o.Str("status") is { } status) yield return new(o, id, status, o.Dec("filledQuantity") ?? 0, entered, isExit);
        foreach (var child in o.Items("childOrderStrategies").SelectMany(c => Flatten(c, entered, true))) yield return child;
    }

    private static IEnumerable<WebhookEvent> Changes(Seen? before, Current now)
    {
        WebhookEvent Event(string type, string verb) => new(type, Describe(now, verb), OrderViews.View(now.Order));
        // Exits arrive along with their order, so they are not announced separately.
        if (before is null && !now.IsExit && now.Status != "REJECTED") yield return Event("order.placed", "Order placed");
        if (now.Status == before?.Status && now.Filled == before.Filled) yield break;
        if (now.Status == "FILLED") yield return Event("order.filled", "Order filled");
        else if (now.Filled > (before?.Filled ?? 0)) yield return Event("order.partially_filled", $"Order partly filled ({now.Filled:0.####} so far)");
        if (now.Status == before?.Status) yield break;
        if (now.Status switch { "CANCELED" => "canceled", "REJECTED" => "rejected", "EXPIRED" => "expired", "REPLACED" => "replaced", _ => null } is { } ending) yield return Event("order." + ending, "Order " + ending);
    }

    private static string Describe(Current o, string verb)
    {
        var legs = string.Join(", ", o.Order.Items("orderLegCollection").Select(l => $"{l.Str("instruction")?.Replace('_', ' ').ToLowerInvariant()} {l.Dec("quantity"):0.####} {l["instrument"].Str("symbol")}"));
        var price = OrderViews.AverageFill(o.Order) is { } p ? $" at {p:0.00##}" : "";
        return $"{verb}: {legs}{price} (order {o.OrderId}, account {JsonShaping.Mask(o.Order.Str("accountNumber") ?? "")})";
    }

    // ---------- Login ----------

    private void CheckLogin(string userId)
    {
        var now = time.GetUtcNow();
        var expires = connections.LoginExpires(userId);
        var told = db.Single("SELECT expires, told FROM login_notices WHERE user_id = $u", r => new { Expires = r.Time(0), Told = r.GetString(1) }, ("$u", userId));
        var state = expires is null || expires <= now ? "ended" : expires - now < TimeSpan.FromDays(1) ? "ending" : "live";
        if (told is not null && told.Told == state && (expires is null || expires == told.Expires)) return;
        // Someone who registered before and signs in again starts fresh. An unknown login that is already over is not news.
        List<WebhookEvent> events = state switch
        {
            "ending" => [new("login.ending", $"The Schwab login ends at {expires:yyyy-MM-dd HH:mm} UTC. Sign in again before then to keep orders and alerts watched.", new { expires })],
            "ended" when told is not null => [new("login.ended", "The Schwab login has ended. Orders and alerts are not watched until someone signs in again.", null)],
            _ => [],
        };
        webhooks.Publish(userId, events, new Statement("INSERT INTO login_notices (user_id, expires, told) VALUES ($u, $e, $t) ON CONFLICT (user_id) DO UPDATE SET expires = $e, told = $t",
            ("$u", userId), ("$e", (expires ?? told?.Expires ?? now).ToUnixTimeSeconds()), ("$t", state)));
    }
}
