using SchwabMcp.Server.Analysis;

namespace SchwabMcp.UnitTests;

public sealed class StudiesTests
{
    private static readonly DateTimeOffset Start = MarketTime.At(new DateOnly(2026, 1, 5), new TimeOnly(0, 0));
    private static readonly StudyData Data = new([.. Enumerable.Range(0, 120).Select(i =>
    {
        var close = Math.Round(100 + 10 * Math.Sin(i / 5.0) + 5 * Math.Cos(i / 3.0) + i * 0.1, 2);
        return new Candle(Start.AddDays(i), (decimal)close, (decimal)Math.Round(close + 1 + i % 3 * 0.5, 2), (decimal)Math.Round(close - 1 - i % 4 * 0.4, 2), (decimal)close, 1000 + i * 37 % 11 * 100);
    })]);

    /// <summary>Last value of each output, from a separate implementation in Python written from the textbook definitions.</summary>
    public static TheoryData<string, double[]> References => new()
    {
        { "sma(20)", [111.26] },
        { "ema(20)", [108.68369042] },
        { "wma(10)", [105.10981818] },
        { "hma(16)", [102.59981127] },
        { "bollinger(20,2)", [111.26, 121.35046084, 101.16953916, -0.04556478] },
        { "keltner(20,1.5)", [111.26, 116.105, 106.415] },
        { "donchian(20)", [118.93, 98.05, 108.49] },
        { "rsi(14)", [22.12445925] },
        { "macd(12,26,9)", [-2.10802038, -0.36671387, -1.74130651] },
        { "stochastic(14,3,3)", [10.86098533, 10.69685623] },
        { "williams_r(14)", [-87.77777778] },
        { "cci(20)", [-174.00774126] },
        { "roc(12)", [-12.09995616] },
        { "atr(14)", [3.41333003] },
        { "adx(14)", [29.62275573, 8.2767913, 31.29587556] },
        { "aroon(25)", [16.0, 100.0] },
        { "obv", [-18200] },
        { "mfi(14)", [0.0] },
        { "cmf(20)", [0.01867433] },
        { "volume_average(50)", [1510.0] },
        { "historical_volatility(20)", [9.87628432] },
        { "ichimoku(9,26,52)", [105.95, 109.12, 104.6425, 106.98] },
        { "supertrend(10,3)", [110.37310909, -1] },
    };

    [Theory]
    [MemberData(nameof(References))]
    public void Matches_the_reference(string study, double[] expected)
    {
        var call = StudyCall.Parse(study);
        Assert.Equal(study, call.Label);
        var actual = call.Run(Data);
        Assert.Equal(call.Study.Outputs.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i][^1]!.Value, 6);
    }

    [Fact] // The worked example published by StockCharts, which starts its averages the same way.
    public void Rsi_matches_a_published_example()
    {
        double[] closes = [44.3389, 44.0902, 44.1497, 43.6124, 44.3278, 44.8264, 45.0955, 45.4245, 45.8433, 46.0826, 45.8931, 46.0328, 45.6140, 46.2820, 46.2820, 46.0028, 46.0328, 46.4116, 46.2222, 45.6439];
        var rsi = StudyCall.Parse("rsi").Run(Of([.. closes.Select(c => (c, c, c, 1.0))]))[0];
        Assert.Null(rsi[13]);
        double[] published = [70.53, 66.32, 66.55, 69.41, 66.36, 57.97];
        for (var i = 0; i < published.Length; i++) Assert.Equal(published[i], rsi[14 + i]!.Value, 0.06);
    }

    [Fact]
    public void Parabolic_sar_follows_a_trend_and_flips()
    {
        var sar = StudyCall.Parse("parabolic_sar").Run(Of([.. Enumerable.Range(0, 20).Select(i => (100.0 + i + 1, 100.0 + i - 1, 100.0 + i, 1.0)), .. Enumerable.Range(0, 10).Select(i => (117.0 - 3 * i, 114.0 - 3 * i, 115.0 - 3 * i, 1.0))]))[0];
        Assert.Null(sar[0]);
        Assert.Equal(99, sar[1]!.Value, 6); // held at the first low
        for (var i = 1; i < 20; i++) Assert.True(sar[i] < 100 + i - 1);
        Assert.Equal(120, sar.Skip(20).Max()!.Value, 6); // the flip starts from the highest high
        Assert.True(sar[^1] > 115 - 27);
    }

    [Fact]
    public void Vwap_starts_again_each_day_and_survives_zero_volume()
    {
        var open = MarketTime.At(new DateOnly(2026, 1, 5), new TimeOnly(9, 30));
        Candle At(DateTimeOffset t, decimal price, decimal volume) => new(t, price, price, price, price, volume);
        var v = StudyCall.Parse("vwap").Run(new StudyData([At(open, 10, 0), At(open.AddMinutes(5), 10, 100), At(open.AddMinutes(10), 20, 300), At(open.AddDays(1), 50, 10)]))[0];
        Assert.Equal([null, 10, 17.5, 50], v);
    }

    [Fact] // By hand: money moving up is 11 + 12, down is 10.5.
    public void Money_flow_weighs_rises_against_falls() =>
        Assert.Equal(100 * 23 / 33.5, StudyCall.Parse("mfi(3)").Run(Of([(10, 10, 10, 1), (11, 11, 11, 1), (10.5, 10.5, 10.5, 1), (12, 12, 12, 1)]))[0][^1]!.Value, 6);

    private static StudyData Of((double H, double L, double C, double V)[] rows) => new([.. rows.Select((r, i) => new Candle(Start.AddDays(i), (decimal)r.C, (decimal)r.H, (decimal)r.L, (decimal)r.C, (decimal)r.V))]);

    public static TheoryData<string> Names => [.. Studies.All.Select(s => s.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_study_handles_short_flat_and_empty_history(string name)
    {
        var call = StudyCall.Parse(name);
        foreach (var count in new[] { 0, 1, 2, 5, 300 })
        {
            var flat = Of([.. Enumerable.Repeat((10.0, 10.0, 10.0, 0.0), count)]);
            foreach (var output in call.Run(flat))
            {
                Assert.Equal(count, output.Length);
                Assert.All(output, v => Assert.True(v is null || double.IsFinite(v.Value)));
            }
        }
        // The stated warm-up has to be enough for a first value.
        var enough = Of([.. Enumerable.Range(0, call.Warmup + 1).Select(i => (12.0 + i % 5, 8.0 + i % 3, 10.0 + i % 4, 100.0))]);
        Assert.All(call.Run(enough), o => Assert.NotNull(o[^1]));
    }

    [Theory]
    [InlineData("rsi(0)", "whole number from 1 to 500")]
    [InlineData("rsi(1.5)", "whole number")]
    [InlineData("rsi(x)", "whole number")]
    [InlineData("rsi(NaN)", "whole number")]
    [InlineData("rsi(1,2)", "at most 1")]
    [InlineData("bollinger(20,0)", "'deviations'")]
    [InlineData("nope(1)", "no study")]
    [InlineData("rsi(14", "no study")]
    public void Bad_studies_are_explained(string text, string message) => Assert.Contains(message, Assert.Throws<ArgumentException>(() => StudyCall.Parse(text)).Message);

    [Fact]
    public void Inputs_are_optional() => Assert.Equal("macd(5,26,9)", StudyCall.Parse(" MACD( 5 ) ").Label);
}
