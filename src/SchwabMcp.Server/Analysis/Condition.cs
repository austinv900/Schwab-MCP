using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SchwabMcp.Server.Api;

namespace SchwabMcp.Server.Analysis;

/// <summary>Everything a condition can look at for one symbol. Parts that no condition needs stay empty.</summary>
public sealed record Snapshot(Quote Quote, JsonNode? Fundamentals = null, StudyData? Candles = null);

/// <summary>A number, a quote field, a company figure or a study, optionally multiplied: "1.5 * average_volume".</summary>
public sealed partial record Operand(double Factor, string? Field, StudyCall? Study, int Output)
{
    [GeneratedRegex(@"^\s*(?:([-+]?\d+(?:\.\d+)?)\s*\*\s*)?(.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Multiplied();
    [GeneratedRegex(@"^(.*?\)|[a-z0-9_]+?)(?:\.([a-z_]+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WithOutput();

    private static readonly Dictionary<string, Func<Quote, decimal?>> QuoteFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["price"] = q => q.Price, ["bid"] = q => q.Bid, ["ask"] = q => q.Ask, ["mark"] = q => q.Mark, ["change"] = q => q.Change, ["percent_change"] = q => q.PercentChange,
        ["open"] = q => q.Raw["quote"].Dec("openPrice"), ["high"] = q => q.Raw["quote"].Dec("highPrice"), ["low"] = q => q.Raw["quote"].Dec("lowPrice"), ["previous_close"] = q => q.PreviousClose,
        ["gap_percent"] = q => q.Raw["quote"].Dec("openPrice") is > 0 and var o && q.PreviousClose is > 0 and var c ? 100 * (o / c - 1) : null,
        ["volume"] = q => q.Volume, ["average_volume"] = q => q.AverageVolume, ["relative_volume"] = q => q.AverageVolume is > 0 and var a ? q.Volume / a : null,
        ["week_52_high"] = q => q.Raw["quote"].Dec("52WeekHigh"), ["week_52_low"] = q => q.Raw["quote"].Dec("52WeekLow"),
        ["implied_volatility"] = q => q.Raw["quote"].Dec("volatility"), ["delta"] = q => q.Raw["quote"].Dec("delta"), ["open_interest"] = q => q.Raw["quote"].Dec("openInterest"),
    };
    private static readonly Dictionary<string, string> Figures = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pe_ratio"] = "peRatio", ["peg_ratio"] = "pegRatio", ["pb_ratio"] = "pbRatio", ["pr_ratio"] = "prRatio", ["eps"] = "eps", ["market_cap"] = "marketCap", ["dividend_yield"] = "dividendYield",
        ["beta"] = "beta", ["return_on_equity"] = "returnOnEquity", ["net_profit_margin"] = "netProfitMarginTTM", ["debt_to_equity"] = "totalDebtToEquity", ["revenue_change"] = "revChangeTTM", ["eps_change"] = "epsChangePercentTTM",
    };

    public static IEnumerable<string> FieldNames => QuoteFields.Keys.Append("close").Concat(Figures.Keys);

    public bool NeedsCandles => Study is not null || Field == "close";
    public bool NeedsFundamentals => Field is not null && Figures.ContainsKey(Field);
    /// <summary>Whether there is an earlier value to compare with, which crossing needs.</summary>
    public bool HasHistory => Field is null or "price" or "close";
    public int Warmup => Study?.Warmup ?? 1;

    public static Operand Parse(string text)
    {
        if (double.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)) return new(number, null, null, 0);
        var m = Multiplied().Match(text);
        var factor = m.Groups[1].Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
        var name = m.Groups[2].Value.Trim();
        if (FieldNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return new(factor, name.ToLowerInvariant(), null, 0);
        if (WithOutput().Match(name) is { Success: true } s && StudyCall.TryParse(s.Groups[1].Value) is { } study)
        {
            var output = s.Groups[2].Success ? Array.FindIndex(study.Study.Outputs, o => o.Equals(s.Groups[2].Value, StringComparison.OrdinalIgnoreCase)) : 0;
            return output >= 0 ? new(factor, null, study, output) : throw new ArgumentException($"'{study.Study.Name}' has no output '{s.Groups[2].Value}'. It has {string.Join(", ", study.Study.Outputs)}.");
        }
        throw new ArgumentException($"'{name}' is not a number, a study or a known field. Fields: {string.Join(", ", FieldNames)}.");
    }

    /// <param name="back">0 for now, 1 for one candle earlier.</param>
    public double? Value(Snapshot s, int back = 0)
    {
        if (Field is null && Study is null) return Factor;
        double? raw;
        if (Study is not null) raw = s.Candles is { } c && c.Count > back ? Study.Run(c)[Output][^(1 + back)] : null;
        else if (Field == "close" || Field == "price" && back > 0) raw = s.Candles is { } c && c.Count > back ? c.Close[^(1 + back)] : null;
        else if (Figures.TryGetValue(Field!, out var figure)) raw = (double?)s.Fundamentals.Dec(figure);
        else raw = (double?)QuoteFields[Field!](s.Quote);
        return raw * Factor;
    }

    public override string ToString() => Field is null && Study is null ? Factor.ToString(CultureInfo.InvariantCulture)
        : (Factor == 1 ? "" : Factor.ToString(CultureInfo.InvariantCulture) + " * ") + (Field ?? Study!.Label + (Output > 0 ? "." + Study.Study.Outputs[Output] : ""));
}

/// <summary>A test such as "rsi(14) &lt; 30" or "price crosses above sma(50)". Scans and alerts share it.</summary>
public sealed partial record Condition(Operand Left, string Operator, Operand Right)
{
    [GeneratedRegex(@"^(.+?)\s*(>=|<=|>|<|\bcrosses\s+above\b|\bcrosses\s+below\b)\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public bool Crosses => Operator.StartsWith("crosses", StringComparison.Ordinal);
    public bool NeedsCandles => Crosses || Left.NeedsCandles || Right.NeedsCandles;
    public bool NeedsFundamentals => Left.NeedsFundamentals || Right.NeedsFundamentals;
    public int Warmup => Math.Max(Left.Warmup, Right.Warmup) + 2;

    public static Condition Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200 || Pattern().Match(text.Trim()) is not { Success: true } m)
            throw new ArgumentException($"'{text}' is not a condition. Write something like 'rsi(14) < 30', 'price > sma(50)' or 'price crosses above 200'.");
        var c = new Condition(Operand.Parse(m.Groups[1].Value), Regex.Replace(m.Groups[2].Value.ToLowerInvariant(), @"\s+", " "), Operand.Parse(m.Groups[3].Value));
        if (c is { Left: { Field: null, Study: null }, Right: { Field: null, Study: null } }) throw new ArgumentException($"'{text}' compares two numbers.");
        if (c.Crosses && !(c.Left.HasHistory && c.Right.HasHistory)) throw new ArgumentException("Only price, close, studies and numbers can cross each other.");
        return c;
    }

    /// <summary>Null when a value is missing, which is neither true nor false.</summary>
    public bool? Test(Snapshot s)
    {
        if (Left.Value(s) is not { } l || Right.Value(s) is not { } r) return null;
        switch (Operator)
        {
            case ">": return l > r;
            case "<": return l < r;
            case ">=": return l >= r;
            case "<=": return l <= r;
        }
        if (Left.Value(s, 1) is not { } before || Right.Value(s, 1) is not { } other) return null;
        return Operator == "crosses above" ? before <= other && l > r : before >= other && l < r;
    }

    public override string ToString() => $"{Left} {Operator} {Right}";
}
