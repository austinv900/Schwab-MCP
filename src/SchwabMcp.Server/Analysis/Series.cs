namespace SchwabMcp.Server.Analysis;

/// <summary>Building blocks for studies. A null means there isn't enough history yet.</summary>
internal static class Series
{
    public static double?[] Map(int count, Func<int, double?> f) => [.. Enumerable.Range(0, count).Select(f)];
    public static double?[] Zip(double?[] a, double?[] b, Func<double, double, double?> f) => Map(a.Length, i => a[i] is { } x && b[i] is { } y ? f(x, y) : null);

    /// <summary>Applies a function to each full window of values.</summary>
    public static double?[] Window(double?[] x, int length, Func<double[], double?> f) => Map(x.Length, i =>
    {
        if (i + 1 < length) return null;
        var w = new double[length];
        for (var k = 0; k < length; k++)
        {
            if (x[i - length + 1 + k] is not { } v) return null;
            w[k] = v;
        }
        return f(w);
    });

    public static double?[] Sma(double?[] x, int length) => Window(x, length, w => w.Average());
    public static double?[] High(double?[] x, int length) => Window(x, length, w => w.Max());
    public static double?[] Low(double?[] x, int length) => Window(x, length, w => w.Min());
    public static double?[] Deviation(double?[] x, int length) => Window(x, length, w =>
    {
        var mean = w.Average();
        return Math.Sqrt(w.Sum(v => (v - mean) * (v - mean)) / w.Length);
    });

    public static double?[] Ema(double?[] x, int length) => Smooth(x, length, 2.0 / (length + 1));
    /// <summary>Wilder's average, used by RSI, ATR and ADX.</summary>
    public static double?[] Wilder(double?[] x, int length) => Smooth(x, length, 1.0 / length);

    // Starts from the simple average of the first full window.
    private static double?[] Smooth(double?[] x, int length, double weight)
    {
        var result = new double?[x.Length];
        double sum = 0;
        double? last = null;
        var seen = 0;
        for (var i = 0; i < x.Length; i++)
        {
            if (x[i] is not { } v) continue;
            if (last is { } p) last = p + weight * (v - p);
            else { sum += v; if (++seen == length) last = sum / length; }
            result[i] = last;
        }
        return result;
    }
}
