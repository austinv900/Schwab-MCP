using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace SchwabMcp.Server.Auth;

/// <summary>What an MCP client asked for when it opened the sign-in page.</summary>
public sealed record AuthorizationRequest(string ClientId, string ClientName, string RedirectUri, string Challenge, string? State, string[] Scopes, long Exp);

/// <summary>A sign-in that has gone to Schwab and not come back yet.</summary>
public sealed record PendingSignIn(AuthorizationRequest Request, string AppKey, string AppSecret, string Callback, string[] Scopes, decimal? MaxOrderCost, string BrowserSecret)
{
    public override string ToString() => nameof(PendingSignIn);
}

public sealed record IssuedCode(AuthorizationRequest Request, string UserId, string[] Scopes, decimal? MaxOrderCost);

/// <summary>Short-lived values that work once. Kept in memory only, so app secrets of abandoned sign-ins never reach the disk.</summary>
public sealed class OneTimeStore<T>(TimeProvider time, TimeSpan lifetime) where T : class
{
    private const int Capacity = 10_000;
    private readonly ConcurrentDictionary<string, (T Value, DateTimeOffset Expires)> _items = new();

    public string Add(T value)
    {
        var now = time.GetUtcNow();
        foreach (var (key, item) in _items)
            if (item.Expires <= now) _items.TryRemove(key, out _);
        if (_items.Count >= Capacity) throw new InvalidOperationException("Too many sign-ins are in progress.");
        var id = Sealer.NewSecret();
        _items[id] = (value, now + lifetime);
        return id;
    }

    public T? Peek(string? id) => id is not null && _items.TryGetValue(id, out var item) && item.Expires > time.GetUtcNow() ? item.Value : null;
    public T? Take(string? id) => id is not null && _items.TryRemove(id, out var item) && item.Expires > time.GetUtcNow() ? item.Value : null;
}

internal static class Secrets
{
    public static bool Same(string? a, string? b) =>
        a is not null && b is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
