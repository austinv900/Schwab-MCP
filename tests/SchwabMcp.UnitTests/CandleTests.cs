using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;

namespace SchwabMcp.UnitTests;

public sealed class CandleTests
{
    [Fact]
    public void Hours_start_at_the_open_and_never_span_two_days()
    {
        var open = MarketTime.At(new DateOnly(2027, 1, 14), new TimeOnly(9, 30));
        var half = Enumerable.Range(0, 13).Select(i => new Candle(open.AddMinutes(30 * i), i, i + 10, i - 10, i + 1, 100)).ToList();
        var next = half.Select(c => c with { Time = c.Time.AddDays(1) });
        var hours = Candle.Combine(half.Concat(next), 60);
        Assert.Equal(14, hours.Count);
        Assert.Equal(new Candle(open, 0, 11, -10, 2, 200), hours[0]);
        Assert.Equal((100m, open.AddHours(6)), (hours[6].Volume, hours[6].Time)); // 15:30 to 16:00 stands alone
        Assert.Equal(open.AddDays(1), hours[7].Time);
        // Before the open counts backwards from it.
        Assert.Equal(2, Candle.Combine([half[0] with { Time = open.AddMinutes(-30) }, half[0]], 60).Count);
    }

    [Fact]
    public void Intervals_ask_for_enough_history()
    {
        foreach (var i in Interval.All)
        {
            var days = i.Reach(200).TotalDays;
            var needed = i.Intraday ? 200 / (390.0 / i.Minutes) * 1.4 : 200 * i.Minutes / 1440.0 * (i.Name == "1d" ? 1.4 : 1);
            Assert.True(days > needed, $"{i.Name}: {days} days for {needed}");
        }
        Assert.Same(Interval.All[0], Interval.Parse(" 1M "));
        Assert.Throws<ArgumentException>(() => Interval.Parse("3m"));
    }
}
