using SchwabMcp.Server.Storage;

namespace SchwabMcp.Server.Trading;

public sealed record LoggedOrder(string Account, string Action, string Input, string Status, string? OrderId, string? Detail, DateTimeOffset Time);

/// <summary>A record of every attempt to trade. It also stops the same request from being sent twice.</summary>
public sealed class OrderLog(Database db, TimeProvider time)
{
    public LoggedOrder? Find(string userId, string key) => db.Single(
        "SELECT account, action, input, status, order_id, detail, time FROM order_log WHERE user_id = $u AND idempotency_key = $k",
        r => new LoggedOrder(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.Text(4), r.Text(5), r.Time(6)), ("$u", userId), ("$k", key));

    /// <summary>Written before anything is sent, so a crash still leaves a trace.</summary>
    public long Begin(string userId, string account, string action, string input, string request, string? key) =>
        Insert(userId, account, action, input, request, "sending", null, key);

    public void Refused(string userId, string account, string action, string input, string reason) =>
        Insert(userId, account, action, input, "", "refused", reason, null);

    private long Insert(string userId, string account, string action, string input, string request, string status, string? detail, string? key) => long.Parse(db.Single(
        """
        INSERT INTO order_log (user_id, time, account, action, input, request, status, detail, idempotency_key)
        VALUES ($u, $t, $a, $x, $i, $r, $s, $d, $k) RETURNING id
        """, r => r.GetString(0), ("$u", userId), ("$t", time.GetUtcNow().ToUnixTimeSeconds()), ("$a", account), ("$x", action), ("$i", input), ("$r", request), ("$s", status), ("$d", detail), ("$k", key))!);

    /// <summary>A definite rejection frees the key, so the corrected order can use it again.</summary>
    public void Finish(long id, string status, string? orderId, string? detail) => db.Execute(
        "UPDATE order_log SET status = $s, order_id = $o, detail = $d, idempotency_key = CASE WHEN $s = 'rejected' THEN NULL ELSE idempotency_key END WHERE id = $id",
        ("$s", status), ("$o", orderId), ("$d", detail), ("$id", id));
}
