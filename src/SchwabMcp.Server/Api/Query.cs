using System.Collections;
using System.Globalization;
using System.Text;

namespace SchwabMcp.Server.Api;

/// <summary>Query string builder. Skips nulls, joins lists with commas, and formats invariantly.</summary>
public sealed class Query : IEnumerable
{
    private readonly StringBuilder _text = new();

    public void Add(string name, object? value)
    {
        var text = value switch
        {
            null => "",
            string s => s,
            bool b => b ? "true" : "false",
            DateTimeOffset d => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            IEnumerable<string> many => string.Join(',', many),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        };
        if (text.Length == 0) return;
        _text.Append(_text.Length == 0 ? '?' : '&').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(text));
    }

    public override string ToString() => _text.ToString();
    public IEnumerator GetEnumerator() => _text.ToString().GetEnumerator();
}
