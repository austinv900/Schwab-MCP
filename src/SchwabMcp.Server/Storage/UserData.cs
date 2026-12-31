using System.Text.Json;
using SchwabMcp.Server.Auth;

namespace SchwabMcp.Server.Storage;

/// <summary>Watchlists and scans of the current user. There is no way to ask it for anyone else's.</summary>
public sealed class UserData(Database db, ICurrentUser user, TimeProvider time)
{
    public const int MaxLists = 100;
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    public List<(string Name, string[] Symbols, DateTimeOffset Updated)> Watchlists() => db.Query(
        "SELECT name, symbols, updated FROM watchlists WHERE user_id = $u ORDER BY name", r => (r.GetString(0), Split(r.GetString(1)), r.Time(2)), ("$u", user.UserId));

    public (string Name, string[] Symbols)? Watchlist(string name) => db.Query(
        "SELECT name, symbols FROM watchlists WHERE user_id = $u AND name = $n", r => (r.GetString(0), Split(r.GetString(1))), ("$u", user.UserId), ("$n", name)) is [var found] ? found : null;

    public void SaveWatchlist(string name, IEnumerable<string> symbols)
    {
        CheckRoom("watchlists", name);
        db.Execute("INSERT INTO watchlists (user_id, name, symbols, updated) VALUES ($u, $n, $s, $t) ON CONFLICT (user_id, name) DO UPDATE SET symbols = $s, updated = $t",
            ("$u", user.UserId), ("$n", name), ("$s", string.Join('\n', symbols)), ("$t", Now));
    }

    public bool DeleteWatchlist(string name) => db.Execute("DELETE FROM watchlists WHERE user_id = $u AND name = $n", ("$u", user.UserId), ("$n", name)) > 0;

    public List<(string Name, string Definition)> Scans() => db.Query(
        "SELECT name, definition FROM scans WHERE user_id = $u ORDER BY name", r => (r.GetString(0), r.GetString(1)), ("$u", user.UserId));

    public T? Scan<T>(string name) where T : class => db.Single(
        "SELECT definition FROM scans WHERE user_id = $u AND name = $n", r => r.GetString(0), ("$u", user.UserId), ("$n", name)) is { } json ? JsonSerializer.Deserialize<T>(json) : null;

    public void SaveScan<T>(string name, T definition)
    {
        CheckRoom("scans", name);
        db.Execute("INSERT INTO scans (user_id, name, definition, updated) VALUES ($u, $n, $d, $t) ON CONFLICT (user_id, name) DO UPDATE SET definition = $d, updated = $t",
            ("$u", user.UserId), ("$n", name), ("$d", JsonSerializer.Serialize(definition)), ("$t", Now));
    }

    public bool DeleteScan(string name) => db.Execute("DELETE FROM scans WHERE user_id = $u AND name = $n", ("$u", user.UserId), ("$n", name)) > 0;

    private void CheckRoom(string table, string name)
    {
        if (db.Query($"SELECT name FROM {table} WHERE user_id = $u AND name <> $n", r => r.GetString(0), ("$u", user.UserId), ("$n", name)).Count >= MaxLists)
            throw new ArgumentException($"You already have {MaxLists} {table}. Delete one first.");
    }

    /// <summary>Checks a name chosen by the user.</summary>
    public static string Name(string? name) => name?.Trim() is { Length: > 0 and <= 60 } n && !n.Any(char.IsControl) ? n : throw new ArgumentException("'name' must be from 1 to 60 characters.");

    private static string[] Split(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}
