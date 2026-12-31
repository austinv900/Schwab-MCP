using SchwabMcp.Server.Auth;

namespace SchwabMcp.Server.Storage;

/// <summary>What the server needs to act for one user at Schwab. Always encrypted at rest.</summary>
public sealed record SchwabConnection(string AppKey, string AppSecret, string AccessToken, string RefreshToken, long AccessExpires, long LoginExpires)
{
    // Records print every property by default, which would put secrets in logs.
    public override string ToString() => nameof(SchwabConnection);
}

/// <summary>One MCP client that a user signed in.</summary>
public sealed record ClientGrant(string Id, string UserId, string ClientName, string[] Scopes, decimal? MaxOrderCost);

public sealed class ConnectionStore(Database db, Sealer sealer, TimeProvider time)
{
    /// <summary>Two requests racing to refresh is normal; an old token turning up later means it was copied.</summary>
    private static readonly TimeSpan ReuseGrace = TimeSpan.FromSeconds(60);

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();
    private static string Purpose(string userId) => "connection/" + userId;

    public SchwabConnection? Load(string userId) =>
        db.Single("SELECT secrets FROM connections WHERE user_id = $u", r => r.GetString(0), ("$u", userId)) is { } text
            ? sealer.Open<SchwabConnection>(text, Purpose(userId)) : null;

    public void Save(string userId, SchwabConnection c) => db.Execute(
        """
        INSERT INTO connections (user_id, secrets, login_expires) VALUES ($u, $s, $e)
        ON CONFLICT (user_id) DO UPDATE SET secrets = $s, login_expires = $e
        """, ("$u", userId), ("$s", sealer.Seal(c, Purpose(userId))), ("$e", c.LoginExpires));

    /// <summary>Forgets the Schwab tokens but keeps the user's clients, which will be asked to sign in again.</summary>
    public void DeleteConnection(string userId) => db.Execute("DELETE FROM connections WHERE user_id = $u", ("$u", userId));

    public DateTimeOffset? LoginExpires(string userId) =>
        db.Single("SELECT login_expires FROM connections WHERE user_id = $u", r => (object)r.Time(0), ("$u", userId)) as DateTimeOffset?;

    public bool IsLoginLive(string userId) => LoginExpires(userId) is { } e && e > time.GetUtcNow();

    public void DeleteGrants(string userId) => db.Execute("DELETE FROM grants WHERE user_id = $u", ("$u", userId));

    /// <summary>Removes watchlists, scans, alerts and webhooks. The order log stays, as a record of what was traded.</summary>
    public void DeleteUserData(string userId)
    {
        foreach (var table in (string[])["watchlists", "scans", "alerts", "webhooks", "deliveries", "order_watch", "order_states", "login_notices"])
            db.Execute($"DELETE FROM {table} WHERE user_id = $u", ("$u", userId));
    }

    public (ClientGrant Grant, string RefreshToken) CreateGrant(string userId, string clientName, string[] scopes, decimal? maxOrderCost, TimeSpan lifetime)
    {
        db.Execute("DELETE FROM grants WHERE expires < $now", ("$now", Now));
        var grant = new ClientGrant(Guid.NewGuid().ToString("N"), userId, clientName, scopes, maxOrderCost);
        var secret = Sealer.NewSecret();
        db.Execute(
            """
            INSERT INTO grants (id, user_id, client_name, scopes, max_order_cost, refresh_hash, rotated_at, expires)
            VALUES ($id, $u, $c, $s, $m, $h, $now, $e)
            """, ("$id", grant.Id), ("$u", userId), ("$c", clientName), ("$s", string.Join(' ', scopes)),
            ("$m", maxOrderCost?.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("$h", Hash(secret)), ("$now", Now), ("$e", Now + (long)lifetime.TotalSeconds));
        return (grant, grant.Id + "." + secret);
    }

    public ClientGrant? FindGrant(string id) => db.Single(
        "SELECT id, user_id, client_name, scopes, max_order_cost FROM grants WHERE id = $id AND expires > $now", Map, ("$id", id), ("$now", Now));

    /// <summary>Swaps a refresh token for a new one. Each works once.</summary>
    public (ClientGrant Grant, string RefreshToken)? RotateGrant(string? refreshToken, TimeSpan lifetime)
    {
        if (refreshToken?.Split('.') is not [var id, var secret] || FindGrant(id) is not { } grant) return null;
        var hash = Hash(secret);
        var next = Sealer.NewSecret();
        // The hash check and the swap are one statement, so only one of two racing requests can win.
        var won = db.Execute(
            "UPDATE grants SET previous_hash = refresh_hash, refresh_hash = $next, rotated_at = $now, expires = $e WHERE id = $id AND refresh_hash = $h",
            ("$next", Hash(next)), ("$now", Now), ("$e", Now + (long)lifetime.TotalSeconds), ("$id", id), ("$h", hash));
        if (won == 1) return (grant, id + "." + next);

        // Reused long after it was replaced: someone else may hold it, so end this client's access.
        db.Execute("DELETE FROM grants WHERE id = $id AND previous_hash = $h AND rotated_at < $cutoff",
            ("$id", id), ("$h", hash), ("$cutoff", Now - (long)ReuseGrace.TotalSeconds));
        return null;
    }

    private string Hash(string secret) => sealer.Fingerprint(secret, "refresh");

    private static ClientGrant Map(Microsoft.Data.Sqlite.SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3).Split(' '), r.Text(4) is { } m ? decimal.Parse(m, System.Globalization.CultureInfo.InvariantCulture) : null);
}
