using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SchwabMcp.Server.Api;

/// <summary>Reads loosely typed API JSON and trims it down for a model to read.</summary>
public static class JsonShaping
{
    private static readonly HashSet<string> AccountNumbers = new(StringComparer.OrdinalIgnoreCase) { "accountNumber", "accountId", "displayAcctId", "primaryAccountNumber" };

    /// <summary>Copies a node without empty values or Schwab's -999 "no data" marker, and with account numbers masked.</summary>
    public static JsonNode? Prune(JsonNode? node, string? key = null)
    {
        switch (node)
        {
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (k, v) in o)
                    if (Prune(v, k) is { } kept) copy[k] = kept;
                return copy.Count == 0 ? null : copy;
            case JsonArray a:
                var items = new JsonArray();
                foreach (var item in a)
                    if (Prune(item) is { } kept) items.Add(kept);
                return items.Count == 0 ? null : items;
            case JsonValue v:
                if (key is not null && AccountNumbers.Contains(key)) return Mask(v.ToString());
                if (v.GetValueKind() == JsonValueKind.String && v.ToString().Length == 0) return null;
                return IsMissing(v) ? null : v.DeepClone();
            default:
                return null;
        }
    }

    public static string Mask(string accountNumber) => "****" + (accountNumber.Length > 4 ? accountNumber[^4..] : "");

    /// <summary>Hides account numbers in free text, such as Schwab's error messages. They have 8 digits; order ids are longer.</summary>
    public static string MaskIn(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"(?<!\d)\d{8}(?!\d)", m => Mask(m.Value));

    private static bool IsMissing(JsonValue v) =>
        v.GetValueKind() == JsonValueKind.Number && decimal.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d == -999;

    public static string? Str(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.ToString() is { Length: > 0 } s ? s : null;

    public static bool? Flag(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? node[key]!.GetValue<bool>() : null;

    public static decimal? Dec(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && !IsMissing(v) &&
        decimal.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static DateTimeOffset? Millis(this JsonNode? node, string key) =>
        node.Dec(key) is { } ms and > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null;

    public static IEnumerable<JsonObject> Items(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonArray a ? a.OfType<JsonObject>() : [];
}
