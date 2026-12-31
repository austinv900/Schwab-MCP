using System.Globalization;
using System.Text.RegularExpressions;

namespace SchwabMcp.Server.Analysis;

/// <summary>An option contract. Schwab writes "AAPL  270115C00200000"; thinkorswim writes ".AAPL270115C200". Both are read.</summary>
public sealed partial record OptionSymbol(string Root, DateOnly Expiration, bool IsCall, decimal Strike)
{
    [GeneratedRegex(@"^(\.?)([A-Z]{1,5}\d?)\s*(\d{6})([CP])(\d{1,8}(?:\.\d{1,3})?)$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static OptionSymbol? Parse(string? text)
    {
        if (text is null || Pattern().Match(text.Trim().ToUpperInvariant()) is not { Success: true } m) return null;
        if (!DateOnly.TryParseExact(m.Groups[3].Value, "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiration)) return null;
        var digits = m.Groups[5].Value;
        var strike = decimal.Parse(digits, CultureInfo.InvariantCulture);
        // Eight digits without a leading dot is the exchange format, in thousandths of a dollar.
        if (m.Groups[1].Length == 0 && digits.Length == 8 && !digits.Contains('.')) strike /= 1000;
        return strike is > 0 and < 100_000 ? new OptionSymbol(m.Groups[2].Value, expiration, m.Groups[4].Value == "C", strike) : null;
    }

    /// <summary>Upper-cases a symbol and puts options in Schwab's format.</summary>
    public static string Normalize(string symbol) => Parse(symbol)?.ToString() ?? symbol.Trim().ToUpperInvariant();

    /// <summary>When trading in the contract ends: 4 pm New York time on the expiration date.</summary>
    public DateTimeOffset ExpiresAt => MarketTime.At(Expiration, new TimeOnly(16, 0));

    public double YearsLeft(DateTimeOffset now) => Math.Max(0, (ExpiresAt - now).TotalDays / 365.0);

    public override string ToString() =>
        $"{Root,-6}{Expiration.ToString("yyMMdd", CultureInfo.InvariantCulture)}{(IsCall ? 'C' : 'P')}{(long)(Strike * 1000):D8}";
}
