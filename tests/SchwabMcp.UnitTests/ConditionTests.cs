using System.Text.Json.Nodes;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;

namespace SchwabMcp.UnitTests;

public sealed class ConditionTests
{
    private static readonly Quote Quote = new("X", (JsonObject)JsonNode.Parse("""
        {"quote":{"lastPrice":110,"bidPrice":109,"openPrice":105,"closePrice":100,"netPercentChange":10,"totalVolume":3000},"fundamental":{"avg10DaysVolume":1000}}
        """)!);
    /// <summary>Closes 100, 99, 98 ... then a jump to 110.</summary>
    private static readonly Snapshot Now = new(Quote, JsonNode.Parse("""{"peRatio":12,"marketCap":5000}"""),
        new StudyData([.. Enumerable.Range(0, 30).Select(i => i == 29 ? 110m : 130 - i).Select((c, i) => new Candle(DateTimeOffset.UnixEpoch.AddDays(i), c, c, c, c, 1))]));

    [Theory]
    [InlineData("price > 100", true)]
    [InlineData("PRICE >= 110", true)]
    [InlineData("price < 110", false)]
    [InlineData("price<=110", true)]
    [InlineData("percent_change > -5", true)]
    [InlineData("volume > 2.5 * average_volume", true)]
    [InlineData("relative_volume > 3.5", false)]
    [InlineData("gap_percent >= 4.9", true)]
    [InlineData("pe_ratio < 15", true)]
    [InlineData("market_cap > 6000", false)]
    [InlineData("price crosses above 105", true)]
    [InlineData("price crosses above 95", false)]
    [InlineData("price crosses below 105", false)]
    [InlineData("sma(1) crosses  above sma(5)", true)]
    [InlineData("105 crosses below close", true)]
    [InlineData("close > bollinger(20,2).lower", true)]
    [InlineData("1.04 * sma(3) < price", true)]
    public void Conditions(string text, bool expected) => Assert.Equal(expected, Condition.Parse(text).Test(Now));

    [Theory]
    [InlineData("eps > 1")] // no such figure
    [InlineData("ask > 1")] // no such field in the quote
    [InlineData("sma(200) > 1")] // not enough candles
    public void Missing_values_are_neither_true_nor_false(string text) => Assert.Null(Condition.Parse(text).Test(Now));

    [Fact]
    public void Without_candles_a_crossing_is_unknown() => Assert.Null(Condition.Parse("price crosses above 105").Test(new Snapshot(Quote)));

    [Theory]
    [InlineData("", "not a condition")]
    [InlineData("price", "not a condition")]
    [InlineData("price = 5", "not a condition")]
    [InlineData("price > ", "not a condition")]
    [InlineData("5 > 3", "two numbers")]
    [InlineData("wat > 3", "Fields:")]
    [InlineData("macd.nope > 3", "no output")]
    [InlineData("rsi(9999) > 3", "from 1 to 500")]
    [InlineData("volume crosses above 5", "can cross")]
    [InlineData("price > 5 > 6", "Fields:")]
    public void Mistakes_are_explained(string text, string message) => Assert.Contains(message, Assert.Throws<ArgumentException>(() => Condition.Parse(text)).Message);

    [Fact]
    public void Only_the_data_that_is_needed_is_asked_for()
    {
        Assert.Equal((false, false), Needs("volume > 5"));
        Assert.Equal((true, false), Needs("rsi > 5"));
        Assert.Equal((false, true), Needs("pe_ratio > 5"));
        Assert.Equal((true, false), Needs("price crosses above 5"));
        Assert.True(Condition.Parse("sma(200) > sma(50)").Warmup >= 200);
        Assert.Equal("1.5 * macd(12,26,9).signal > 3", Condition.Parse("1.5*MACD.signal > 3").ToString());
        static (bool, bool) Needs(string t) => (Condition.Parse(t).NeedsCandles, Condition.Parse(t).NeedsFundamentals);
    }
}
