using System.Globalization;
using System.Text.RegularExpressions;
using static SchwabMcp.Server.Analysis.Series;

namespace SchwabMcp.Server.Analysis;

public sealed record StudyInput(string Name, double Default, double Min, double Max, bool Whole = true);

/// <param name="Warmup">Candles needed before the first dependable value.</param>
public sealed record Study(string Name, string Description, StudyInput[] Inputs, string[] Outputs, Func<double[], int> Warmup, Func<StudyData, double[], double?[][]> Calculate);

/// <summary>Candles split into columns.</summary>
public sealed class StudyData(IReadOnlyList<Candle> candles, double barsPerYear = 252)
{
    public IReadOnlyList<Candle> Candles { get; } = candles;
    public double BarsPerYear { get; } = barsPerYear;
    public int Count => Candles.Count;
    public double?[] Open { get; } = [.. candles.Select(c => (double?)c.Open)];
    public double?[] High { get; } = [.. candles.Select(c => (double?)c.High)];
    public double?[] Low { get; } = [.. candles.Select(c => (double?)c.Low)];
    public double?[] Close { get; } = [.. candles.Select(c => (double?)c.Close)];
    public double?[] Volume { get; } = [.. candles.Select(c => (double?)c.Volume)];
    public double?[] Typical => Map(Count, i => (High[i] + Low[i] + Close[i]) / 3);
    public double?[] TrueRange => Map(Count, i => i == 0 ? High[i] - Low[i]
        : Math.Max(High[i]!.Value, Close[i - 1]!.Value) - Math.Min(Low[i]!.Value, Close[i - 1]!.Value));
}

/// <summary>One study with chosen inputs, written like "rsi(14)" or "macd(12,26,9)".</summary>
public sealed partial record StudyCall(Study Study, double[] Inputs)
{
    [GeneratedRegex(@"^\s*([a-z][a-z0-9_]*)\s*(?:\(([^()]*)\))?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public int Warmup => Study.Warmup(Inputs);
    public string Label => Study.Inputs.Length == 0 ? Study.Name : $"{Study.Name}({string.Join(',', Inputs.Select(i => i.ToString(CultureInfo.InvariantCulture)))})";
    public double?[][] Run(StudyData data) => Study.Calculate(data, Inputs);

    public static StudyCall? TryParse(string text)
    {
        if (Pattern().Match(text) is not { Success: true } m || Studies.All.FirstOrDefault(s => s.Name.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) is not { } study) return null;
        var given = m.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (given.Length > study.Inputs.Length)
            throw new ArgumentException($"'{study.Name}' takes at most {study.Inputs.Length} inputs: {string.Join(", ", study.Inputs.Select(i => i.Name))}.");
        var values = study.Inputs.Select((input, i) =>
        {
            if (i >= given.Length) return input.Default;
            if (!double.TryParse(given[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !(v >= input.Min && v <= input.Max) || input.Whole && v != Math.Floor(v))
                throw new ArgumentException($"The '{input.Name}' input of {study.Name} must be a {(input.Whole ? "whole " : "")}number from {input.Min.ToString(CultureInfo.InvariantCulture)} to {input.Max.ToString(CultureInfo.InvariantCulture)}.");
            return v;
        }).ToArray();
        return new StudyCall(study, values);
    }

    public static StudyCall Parse(string text) => TryParse(text) ?? throw new ArgumentException($"There is no study '{text}'. list_studies shows them all.");
}

public static class Studies
{
    private static StudyInput Length(double value, string name = "length", double min = 1) => new(name, value, min, 500);
    private static StudyInput Factor(double value, string name = "factor") => new(name, value, 0.01, 100, false);
    private static readonly Func<double[], int> First = p => (int)p[0];
    // Exponential averages remember everything, so they need several times their length to settle.
    private static readonly Func<double[], int> Settled = p => (int)p[0] * 4;

    public static readonly Study[] All =
    [
        new("sma", "Simple moving average of the close", [Length(20)], ["value"], First, (d, p) => [Sma(d.Close, (int)p[0])]),
        new("ema", "Exponential moving average of the close", [Length(20)], ["value"], Settled, (d, p) => [Ema(d.Close, (int)p[0])]),
        new("wma", "Weighted moving average of the close", [Length(20)], ["value"], First, (d, p) => [Weighted(d.Close, (int)p[0])]),
        new("hma", "Hull moving average, faster to turn than the others", [Length(20, min: 4)], ["value"], p => (int)p[0] * 2, (d, p) =>
        {
            var n = (int)p[0];
            return [Weighted(Zip(Weighted(d.Close, n / 2), Weighted(d.Close, n), (half, full) => 2 * half - full), (int)Math.Round(Math.Sqrt(n)))];
        }),
        new("vwap", "Volume-weighted average price since the start of each day. For intraday candles", [], ["value"], _ => 400, (d, _) => [Vwap(d)]),
        new("bollinger", "Bollinger bands around a simple average", [Length(20), Factor(2, "deviations")], ["middle", "upper", "lower", "percent_b"], First, (d, p) =>
        {
            var middle = Sma(d.Close, (int)p[0]);
            var deviation = Deviation(d.Close, (int)p[0]);
            double?[] upper = Zip(middle, deviation, (m, s) => m + p[1] * s), lower = Zip(middle, deviation, (m, s) => m - p[1] * s);
            return [middle, upper, lower, Map(d.Count, i => upper[i] > lower[i] ? (d.Close[i] - lower[i]) / (upper[i] - lower[i]) : null)];
        }),
        new("keltner", "Keltner channels: a simple average plus and minus the average true range", [Length(20), Factor(1.5)], ["middle", "upper", "lower"], First, (d, p) =>
        {
            var (middle, range) = (Sma(d.Close, (int)p[0]), Sma(d.TrueRange, (int)p[0]));
            return [middle, Zip(middle, range, (m, r) => m + p[1] * r), Zip(middle, range, (m, r) => m - p[1] * r)];
        }),
        new("donchian", "Highest high and lowest low", [Length(20)], ["upper", "lower", "middle"], First, (d, p) =>
        {
            var (upper, lower) = (High(d.High, (int)p[0]), Low(d.Low, (int)p[0]));
            return [upper, lower, Zip(upper, lower, (u, l) => (u + l) / 2)];
        }),
        new("rsi", "Relative strength index, 0 to 100", [Length(14)], ["value"], Settled, (d, p) =>
        {
            var gain = Wilder(Change(d.Close, x => Math.Max(0, x)), (int)p[0]);
            var loss = Wilder(Change(d.Close, x => Math.Max(0, -x)), (int)p[0]);
            return [Zip(gain, loss, (g, l) => g + l == 0 ? 50 : 100 * g / (g + l))];
        }),
        new("macd", "Moving average convergence divergence", [Length(12, "fast"), Length(26, "slow"), Length(9, "signal")], ["value", "signal", "histogram"], p => (int)(p[1] * 4 + p[2]), (d, p) =>
        {
            var value = Zip(Ema(d.Close, (int)p[0]), Ema(d.Close, (int)p[1]), (f, s) => f - s);
            var signal = Ema(value, (int)p[2]);
            return [value, signal, Zip(value, signal, (v, s) => v - s)];
        }),
        new("stochastic", "Stochastic oscillator, 0 to 100", [Length(14), Length(3, "k_smoothing"), Length(3, "d_smoothing")], ["k", "d"], p => (int)p.Sum(), (d, p) =>
        {
            var k = Sma(Position(d, (int)p[0]), (int)p[1]);
            return [k, Sma(k, (int)p[2])];
        }),
        new("williams_r", "Williams %R, -100 to 0", [Length(14)], ["value"], First, (d, p) => [Map(Position(d, (int)p[0]), x => x - 100)]),
        new("cci", "Commodity channel index", [Length(20)], ["value"], First, (d, p) => [Window(d.Typical, (int)p[0], w =>
        {
            var mean = w.Average();
            var spread = w.Average(v => Math.Abs(v - mean));
            return spread == 0 ? 0 : (w[^1] - mean) / (0.015 * spread);
        })]),
        new("roc", "Rate of change in percent", [Length(12)], ["value"], p => (int)p[0] + 1, (d, p) =>
            [Map(d.Count, i => i >= (int)p[0] && d.Close[i - (int)p[0]] is { } old && old != 0 ? 100 * (d.Close[i] / old - 1) : null)]),
        new("atr", "Average true range", [Length(14)], ["value"], Settled, (d, p) => [Wilder(d.TrueRange, (int)p[0])]),
        new("adx", "Trend strength, with the direction lines", [Length(14)], ["value", "plus_di", "minus_di"], p => (int)p[0] * 6, (d, p) => Adx(d, (int)p[0])),
        new("aroon", "How recently the high and low were made, 0 to 100", [Length(25)], ["up", "down"], p => (int)p[0] + 1, (d, p) =>
        {
            var n = (int)p[0];
            // The latest of equal highs or lows counts.
            return [Window(d.High, n + 1, w => 100.0 * Array.LastIndexOf(w, w.Max()) / n), Window(d.Low, n + 1, w => 100.0 * Array.LastIndexOf(w, w.Min()) / n)];
        }),
        new("parabolic_sar", "Parabolic stop and reverse", [Factor(0.02, "step"), Factor(0.2, "maximum")], ["value"], _ => 50, (d, p) => [Sar(d, p[0], p[1])]),
        new("supertrend", "Trailing band from the average true range. Direction is 1 when rising and -1 when falling", [Length(10), Factor(3)], ["value", "direction"], Settled, (d, p) => Supertrend(d, (int)p[0], p[1])),
        new("ichimoku", "Ichimoku cloud, with the spans as drawn at each candle", [Length(9, "conversion"), Length(26, "base"), Length(52, "span")], ["conversion", "base", "span_a", "span_b"], p => (int)(p[1] + p[2]), (d, p) =>
        {
            double?[] Mid(int n) => Zip(High(d.High, n), Low(d.Low, n), (h, l) => (h + l) / 2);
            var shift = (int)p[1];
            double?[] Shifted(double?[] x) => Map(d.Count, i => i >= shift ? x[i - shift] : null);
            var (conversion, baseline) = (Mid((int)p[0]), Mid(shift));
            return [conversion, baseline, Shifted(Zip(conversion, baseline, (a, b) => (a + b) / 2)), Shifted(Mid((int)p[2]))];
        }),
        new("obv", "On-balance volume, counted from the first candle loaded", [], ["value"], _ => 1, (d, _) =>
        {
            double total = 0;
            return [Map(d.Count, i => i == 0 ? 0 : total += Math.Sign(d.Close[i]!.Value - d.Close[i - 1]!.Value) * d.Volume[i]!.Value)];
        }),
        new("mfi", "Money flow index, an RSI weighted by volume", [Length(14)], ["value"], p => (int)p[0] + 1, (d, p) =>
        {
            var t = d.Typical;
            double?[] Flow(int sign) => Map(d.Count, i => i == 0 ? null : Math.Sign(t[i]!.Value - t[i - 1]!.Value) == sign ? t[i] * d.Volume[i] : 0);
            return [Zip(Sma(Flow(1), (int)p[0]), Sma(Flow(-1), (int)p[0]), (up, down) => up + down == 0 ? 50 : 100 * up / (up + down))];
        }),
        new("cmf", "Chaikin money flow, -1 to 1", [Length(20)], ["value"], First, (d, p) =>
        {
            var flow = Map(d.Count, i => d.High[i] == d.Low[i] ? 0 : (2 * d.Close[i] - d.High[i] - d.Low[i]) / (d.High[i] - d.Low[i]) * d.Volume[i]);
            return [Zip(Sma(flow, (int)p[0]), Sma(d.Volume, (int)p[0]), (f, v) => v == 0 ? null : f / v)];
        }),
        new("volume_average", "Simple average of volume", [Length(50)], ["value"], First, (d, p) => [Sma(d.Volume, (int)p[0])]),
        new("historical_volatility", "Realized volatility, annualized, in percent", [Length(20, min: 2)], ["value"], p => (int)p[0] + 1, (d, p) =>
        {
            var returns = Map(d.Count, i => i > 0 && d.Close[i - 1] > 0 && d.Close[i] > 0 ? Math.Log(d.Close[i]!.Value / d.Close[i - 1]!.Value) : null);
            var n = p[0];
            return [Map(Deviation(returns, (int)n), s => 100 * s * Math.Sqrt(n / (n - 1) * d.BarsPerYear))];
        }),
    ];

    private static double?[] Map(double?[] x, Func<double, double?> f) => [.. x.Select(v => v is { } n ? f(n) : null)];
    private static double?[] Map(int count, Func<int, double?> f) => Series.Map(count, f);
    private static double?[] Change(double?[] x, Func<double, double> f) => Map(x.Length, i => i == 0 ? null : f(x[i]!.Value - x[i - 1]!.Value));

    private static double?[] Weighted(double?[] x, int length) => Window(x, length, w => w.Select((v, i) => v * (i + 1)).Sum() / (length * (length + 1) / 2.0));

    /// <summary>Where the close lies between the lowest low and highest high, 0 to 100.</summary>
    private static double?[] Position(StudyData d, int length)
    {
        double?[] high = High(d.High, length), low = Low(d.Low, length);
        return Map(d.Count, i => high[i] is not { } h || low[i] is not { } l ? null : h == l ? 50 : 100 * (d.Close[i] - l) / (h - l));
    }

    private static double?[] Vwap(StudyData d)
    {
        DateOnly day = default;
        double money = 0, volume = 0;
        return Map(d.Count, i =>
        {
            var today = MarketTime.Day(d.Candles[i].Time);
            if (today != day) (day, money, volume) = (today, 0, 0);
            var v = d.Volume[i]!.Value;
            money += (d.High[i] + d.Low[i] + d.Close[i])!.Value / 3 * v;
            volume += v;
            return volume == 0 ? null : money / volume;
        });
    }

    private static double?[][] Adx(StudyData d, int length)
    {
        double? Move(int i, bool up)
        {
            if (i == 0) return null;
            double rise = d.High[i]!.Value - d.High[i - 1]!.Value, fall = d.Low[i - 1]!.Value - d.Low[i]!.Value;
            return up ? rise > fall && rise > 0 ? rise : 0 : fall > rise && fall > 0 ? fall : 0;
        }
        var range = Wilder(Map(d.Count, i => i == 0 ? null : d.TrueRange[i]), length);
        double?[] Line(bool up) => Zip(Wilder(Map(d.Count, i => Move(i, up)), length), range, (m, r) => r == 0 ? 0 : 100 * m / r);
        double?[] plus = Line(true), minus = Line(false);
        return [Wilder(Zip(plus, minus, (a, b) => a + b == 0 ? 0 : 100 * Math.Abs(a - b) / (a + b)), length), plus, minus];
    }

    private static double?[] Sar(StudyData d, double step, double maximum)
    {
        var result = new double?[d.Count];
        if (d.Count < 2) return result;
        double H(int i) => d.High[i]!.Value;
        double L(int i) => d.Low[i]!.Value;
        var rising = d.Close[1] >= d.Close[0];
        double sar = rising ? L(0) : H(0), extreme = rising ? H(0) : L(0), speed = step;
        for (var i = 1; i < d.Count; i++)
        {
            sar += speed * (extreme - sar);
            // The stop may not enter the range of the last two candles.
            sar = rising ? Math.Min(sar, Math.Min(L(i - 1), L(Math.Max(0, i - 2)))) : Math.Max(sar, Math.Max(H(i - 1), H(Math.Max(0, i - 2))));
            if (rising ? L(i) < sar : H(i) > sar) (rising, sar, extreme, speed) = (!rising, extreme, rising ? L(i) : H(i), step);
            else if (rising ? H(i) > extreme : L(i) < extreme) (extreme, speed) = (rising ? H(i) : L(i), Math.Min(maximum, speed + step));
            result[i] = sar;
        }
        return result;
    }

    private static double?[][] Supertrend(StudyData d, int length, double factor)
    {
        var atr = Wilder(d.TrueRange, length);
        double?[] value = new double?[d.Count], direction = new double?[d.Count];
        double upper = 0, lower = 0;
        var rising = true;
        var started = false;
        for (var i = 0; i < d.Count; i++)
        {
            if (atr[i] is not { } a) continue;
            double middle = (d.High[i] + d.Low[i])!.Value / 2, close = d.Close[i]!.Value;
            double up = middle + factor * a, down = middle - factor * a;
            if (!started) (upper, lower, rising, started) = (up, down, true, true);
            else
            {
                var previous = d.Close[i - 1]!.Value;
                // Bands only move toward the price, until it breaks through them.
                upper = up < upper || previous > upper ? up : upper;
                lower = down > lower || previous < lower ? down : lower;
                rising = rising ? close >= lower : close > upper;
            }
            value[i] = rising ? lower : upper;
            direction[i] = rising ? 1 : -1;
        }
        return [value, direction];
    }
}
