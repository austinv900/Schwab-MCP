using System.Globalization;

namespace SchwabMcp.Server.Options;

/// <summary>Server settings, read once at startup from environment variables.</summary>
public sealed class ServerOptions
{
    public string SchwabUrl { get; init; } = "https://api.schwabapi.com";
    public string PublicBaseUrl { get; init; } = "http://localhost:8080";
    public string DatabasePath { get; init; } = "/data/schwab-mcp.db";
    public byte[] TokenEncryptionKey { get; init; } = [];

    public TimeSpan AccessTokenLifetime { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan RefreshTokenLifetime { get; init; } = TimeSpan.FromDays(30);
    public IReadOnlySet<string> AllowedAppKeys { get; init; } = new HashSet<string>();
    /// <summary>Hosts reached over https, or complete addresses for clients with their own URL scheme.</summary>
    public IReadOnlySet<string> AllowedRedirects { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "claude.ai", "claude.com", "chatgpt.com", "vscode.dev", "cursor://anysphere.cursor-mcp/oauth/callback" };
    public int LoginAttemptsPerMinute { get; init; } = 30;

    public bool ReadOnly { get; init; }
    /// <summary>False until MAX_ORDER_COST_USD is given, so trading without a limit is always a deliberate choice.</summary>
    public bool TradingConfigured { get; init; }
    public decimal? MaxOrderCostUsd { get; init; }
    public bool AllowUndefinedRisk { get; init; }
    public bool CanTrade => TradingConfigured && !ReadOnly;

    public int RequestsPerMinute { get; init; } = 120;
    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan AlertInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan OrderCheckInterval { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Addresses that may be called, as scheme, host and port: https://hooks.slack.com or http://my-bot:9000.</summary>
    public IReadOnlySet<string> AllowedWebhookHosts { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public string CallbackUrl => PublicBaseUrl + "/schwab/callback";

    public static ServerOptions FromConfiguration(IConfiguration c)
    {
        var defaults = new ServerOptions();
        var cost = Text(c, "MAX_ORDER_COST_USD");
        var unlimited = "none".Equals(cost, StringComparison.OrdinalIgnoreCase);
        var options = new ServerOptions
        {
            SchwabUrl = Url(c, "SCHWAB_API_URL") ?? defaults.SchwabUrl,
            PublicBaseUrl = Url(c, "PUBLIC_BASE_URL") ?? defaults.PublicBaseUrl,
            DatabasePath = Text(c, "DATABASE_PATH") ?? defaults.DatabasePath,
            TokenEncryptionKey = Key(c, "TOKEN_ENCRYPTION_KEY"),
            AccessTokenLifetime = TimeSpan.FromMinutes(Int(c, "ACCESS_TOKEN_MINUTES", 30, 1, 1440)),
            RefreshTokenLifetime = TimeSpan.FromDays(Int(c, "REFRESH_TOKEN_DAYS", 30, 1, 365)),
            AllowedAppKeys = Set(c, "ALLOWED_APP_KEYS", StringComparer.Ordinal) ?? defaults.AllowedAppKeys,
            AllowedRedirects = Set(c, "ALLOWED_REDIRECTS", StringComparer.OrdinalIgnoreCase) ?? defaults.AllowedRedirects,
            LoginAttemptsPerMinute = Int(c, "LOGIN_ATTEMPTS_PER_MINUTE", 30, 1, 10_000),
            ReadOnly = Bool(c, "READ_ONLY"),
            TradingConfigured = cost is not null,
            MaxOrderCostUsd = cost is null || unlimited ? null
                : Dec(cost) is { } cap && cap > 0 ? cap
                : throw Bad("MAX_ORDER_COST_USD", "must be an amount above 0, or 'none' for no limit"),
            AllowUndefinedRisk = Bool(c, "ALLOW_UNDEFINED_RISK"),
            RequestsPerMinute = Int(c, "REQUESTS_PER_MINUTE", 120, 1, 100_000),
            StreamIdleTimeout = TimeSpan.FromSeconds(Int(c, "STREAM_IDLE_SECONDS", 300, 1, 86_400)),
            AlertInterval = TimeSpan.FromSeconds(Int(c, "ALERT_INTERVAL_SECONDS", 30, 1, 3600)),
            OrderCheckInterval = TimeSpan.FromSeconds(Int(c, "ORDER_CHECK_SECONDS", 15, 5, 3600)),
            AllowedWebhookHosts = Origins(c, "ALLOWED_WEBHOOK_HOSTS"),
        };
        var home = new Uri(options.PublicBaseUrl);
        if (!home.IsLoopback)
        {
            if (home.Scheme != "https") throw Bad("PUBLIC_BASE_URL", "must be https unless it is localhost");
            if (options.AllowedAppKeys.Count == 0) throw Bad("ALLOWED_APP_KEYS", "is required when PUBLIC_BASE_URL is not localhost");
        }
        return options;
    }

    // Blank values count as unset: compose files pass VAR= for anything left empty.
    private static string? Text(IConfiguration c, string name) =>
        string.IsNullOrWhiteSpace(c[name]) ? null : c[name]!.Trim();

    private static string? Url(IConfiguration c, string name)
    {
        if (Text(c, name) is not { } v) return null;
        return Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Query.Length == 0 && u.Fragment.Length == 0
            ? v.TrimEnd('/')
            : throw Bad(name, "must be an absolute http(s) URL");
    }

    private static byte[] Key(IConfiguration c, string name)
    {
        var v = Text(c, name) ?? throw Bad(name, "is required. Generate one with: openssl rand -base64 32");
        var buffer = new byte[v.Length];
        return Convert.TryFromBase64String(v, buffer, out var n) && n == 32
            ? buffer[..32]
            : throw Bad(name, "must be 32 random bytes in base64 (openssl rand -base64 32)");
    }

    private static HashSet<string>? Set(IConfiguration c, string name, StringComparer comparer) =>
        Text(c, name)?.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(comparer);

    private static HashSet<string> Origins(IConfiguration c, string name) => (Set(c, name, StringComparer.OrdinalIgnoreCase) ?? [])
        .Select(v => Uri.TryCreate(v.Contains("://", StringComparison.Ordinal) ? v : "https://" + v, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.UserInfo.Length == 0 && u.PathAndQuery == "/" && u.Fragment.Length == 0 && !v.Contains('*')
            ? u.GetLeftPart(UriPartial.Authority)
            : throw Bad(name, "must list hosts such as hooks.slack.com, or addresses such as http://my-bot:9000")).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Safety switches must not silently fall back to "off" on a typo.
    private static bool Bool(IConfiguration c, string name) => Text(c, name)?.ToLowerInvariant() switch
    {
        null or "false" or "0" or "no" => false,
        "true" or "1" or "yes" => true,
        _ => throw Bad(name, "must be true or false"),
    };

    private static int Int(IConfiguration c, string name, int fallback, int min, int max)
    {
        if (Text(c, name) is not { } v) return fallback;
        return int.TryParse(v, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n
            : throw Bad(name, $"must be a whole number from {min} to {max}");
    }

    private static decimal? Dec(string v) =>
        decimal.TryParse(v, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static InvalidOperationException Bad(string name, string why) => new($"Invalid configuration: {name} {why}.");
}
