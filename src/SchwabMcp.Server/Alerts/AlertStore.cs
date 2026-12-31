using System.Text.Json;
using SchwabMcp.Server.Storage;

namespace SchwabMcp.Server.Alerts;

public sealed record AlertDefinition(string Symbol, string[] Conditions, string Interval, string? Note, string? Webhook, DateTimeOffset Expires);
public sealed record Alert(long Id, string UserId, AlertDefinition Definition, string Status, DateTimeOffset Created, DateTimeOffset? Checked, DateTimeOffset? Triggered, string? Message);

public sealed class AlertStore(Database db, TimeProvider time)
{
    public const int MaxActive = 50;
    private const string Columns = "SELECT CAST(id AS TEXT), user_id, definition, status, created, checked, triggered, message FROM alerts ";
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();
    private static Alert Map(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(long.Parse(r.GetString(0)), r.GetString(1), JsonSerializer.Deserialize<AlertDefinition>(r.GetString(2))!, r.GetString(3), r.Time(4), r.TimeOrNull(5), r.TimeOrNull(6), r.Text(7));

    public Alert Create(string userId, AlertDefinition definition)
    {
        if (List(userId, "active").Count >= MaxActive) throw new ArgumentException($"You already have {MaxActive} active alerts. Delete one first.");
        var id = db.Single("INSERT INTO alerts (user_id, definition, status, created) VALUES ($u, $d, 'active', $t) RETURNING CAST(id AS TEXT)", r => r.GetString(0),
            ("$u", userId), ("$d", JsonSerializer.Serialize(definition)), ("$t", Now))!;
        return new Alert(long.Parse(id), userId, definition, "active", time.GetUtcNow(), null, null, null);
    }

    public List<Alert> List(string userId, string? status = null) =>
        db.Query(Columns + "WHERE user_id = $u AND ($s IS NULL OR status = $s) ORDER BY COALESCE(triggered, created) DESC, id DESC", Map, ("$u", userId), ("$s", status));

    public bool Delete(string userId, long id) => db.Execute("DELETE FROM alerts WHERE user_id = $u AND id = $id", ("$u", userId), ("$id", id)) > 0;

    // ---------- For the background checker, which works for every user ----------

    public List<Alert> AllActive() => db.Query(Columns + "WHERE status = 'active' ORDER BY id", Map);
    public void MarkChecked(long id) => db.Execute("UPDATE alerts SET checked = $t WHERE id = $id", ("$t", Now), ("$id", id));

    /// <summary>False if the alert was deleted or already finished, so each one fires once.</summary>
    public bool Finish(long id, string status, string message) => db.Execute(
        "UPDATE alerts SET status = $s, triggered = CASE WHEN $s = 'triggered' THEN $t END, checked = $t, message = $m WHERE id = $id AND status = 'active'",
        ("$s", status), ("$t", Now), ("$m", message), ("$id", id)) == 1;

    public void AddToMessage(long id, string text) => db.Execute("UPDATE alerts SET message = message || $m WHERE id = $id", ("$m", " " + text), ("$id", id));
}
