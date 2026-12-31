namespace SchwabMcp.Server.Auth;

public static class Scopes
{
    public const string Read = "schwab:read";
    public const string Trade = "schwab:trade";
    public static readonly string[] All = [Read, Trade];

    /// <summary>
    /// Resolves a requested scope string. Nothing requested means everything allowed; trade implies read.
    /// Returns null if a scope is unknown or not within <paramref name="allowed"/>.
    /// </summary>
    public static string[]? Resolve(string? requested, IReadOnlyCollection<string> allowed)
    {
        var parts = (requested ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return [.. allowed];
        if (parts.Any(p => !allowed.Contains(p))) return null;
        return parts.Contains(Trade) ? All : [Read];
    }
}
