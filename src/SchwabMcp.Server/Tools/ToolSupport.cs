using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;

namespace SchwabMcp.Server.Tools;

internal static class ToolSupport
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Json(object? value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Runs a tool body, turning expected failures into MCP errors with readable messages.</summary>
    public static async Task<string> Run(Func<Task<object?>> body)
    {
        try { return Json(await body()); }
        catch (SchwabApiException ex)
        {
            throw new McpException(ex.OutcomeUnknown
                ? ex.Message + " The outcome is unknown: the order may still have gone through. Check list_orders and get_positions before trying again."
                : ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { throw new McpException(ex.Message); }
    }

    public static JsonNode Pruned(JsonNode? json) => JsonShaping.Prune(json) ?? new JsonObject();

    public static DateTimeOffset? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) return d;
        throw new ArgumentException($"'{name}' must be an ISO-8601 date or date-time (e.g. 2027-01-31 or 2027-01-31T14:30:00Z), got '{value}'.");
    }

    public static DateOnly? ParseDay(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d
            : throw new ArgumentException($"'{name}' must be a date like 2027-01-31, got '{value}'.");
    }

    public static int Limit(int value, int max, string name = "limit") =>
        value >= 1 && value <= max ? value : throw new ArgumentException($"'{name}' must be from 1 to {max}.");

    /// <summary>Accepts any casing, spaces or dashes, and returns the canonical upper-case name.</summary>
    public static string Choice(string value, string name, params string[] allowed)
    {
        var v = value.Trim().ToUpperInvariant().Replace(' ', '_').Replace('-', '_');
        return allowed.FirstOrDefault(a => a.Equals(v, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"'{value}' is not a valid {name}. Use one of: {string.Join(", ", allowed).ToLowerInvariant()}.");
    }

    public static string[] Symbols(IEnumerable<string>? symbols, int max)
    {
        var list = (symbols ?? []).Select(Symbol).Distinct().ToArray();
        return list.Length == 0 ? throw new ArgumentException("Give at least one symbol.")
            : list.Length > max ? throw new ArgumentException($"Give at most {max} symbols.") : list;
    }

    /// <summary>Checks a symbol and returns it in Schwab's format.</summary>
    public static string Symbol(string? symbol)
    {
        var s = OptionSymbol.Normalize(symbol ?? "");
        // Commas would be read as a separator by Schwab and quietly turn one symbol into two.
        if (s.Length is 0 or > 40 || s.Any(c => c is ',' or '?' or '#' or '&' || char.IsControl(c))) throw new ArgumentException($"'{symbol}' is not a valid symbol.");
        return s;
    }

    /// <summary>A date for daily candles and longer, or a New York time for intraday ones.</summary>
    public static string CandleTime(Candle c, Interval interval) =>
        MarketTime.Local(c.Time).ToString(interval.Intraday ? "yyyy-MM-ddTHH:mmzzz" : "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>For values placed in a URL path.</summary>
    public static string Id(string value, string name) =>
        value.Trim() is { Length: > 0 and <= 40 } v && v.All(char.IsAsciiDigit) ? v : throw new ArgumentException($"'{name}' must be a number, got '{value}'.");
}
