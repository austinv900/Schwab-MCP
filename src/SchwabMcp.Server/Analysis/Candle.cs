namespace SchwabMcp.Server.Analysis;

public sealed record Candle(DateTimeOffset Time, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume)
{
    /// <summary>Joins intraday candles into longer ones, counted from the 9:30 open so no candle spans two days.</summary>
    public static List<Candle> Combine(IEnumerable<Candle> candles, int minutes) => [.. candles
        .GroupBy(c =>
        {
            var local = MarketTime.Local(c.Time);
            return (local.Date, Bucket: (int)Math.Floor((local.TimeOfDay - MarketTime.Open).TotalMinutes / minutes));
        })
        .Select(g => g.ToList())
        .Select(g => new Candle(g[0].Time, g[0].Open, g.Max(c => c.High), g.Min(c => c.Low), g[^1].Close, g.Sum(c => c.Volume)))];
}
