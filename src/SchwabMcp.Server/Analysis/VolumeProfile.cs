namespace SchwabMcp.Server.Analysis;

public sealed record ProfileLevel(decimal Low, decimal High, decimal Volume);

/// <param name="PointOfControl">Middle of the price level with the most volume.</param>
public sealed record VolumeProfile(IReadOnlyList<ProfileLevel> Levels, decimal PointOfControl, decimal ValueLow, decimal ValueHigh)
{
    /// <summary>Spreads each candle's volume evenly over its range. The value area holds 70% of all volume around the busiest level.</summary>
    public static VolumeProfile? From(IReadOnlyCollection<Candle> candles, int count)
    {
        var used = candles.Where(c => c.Volume > 0).ToList();
        if (used.Count == 0) return null;
        decimal low = used.Min(c => c.Low), high = used.Max(c => c.High);
        if (high == low) return new([new(low, high, used.Sum(c => c.Volume))], low, low, high);
        var size = (high - low) / count;
        var volumes = new decimal[count];
        foreach (var c in used)
        {
            var range = c.High - c.Low;
            for (var i = 0; i < count; i++)
            {
                decimal from = low + i * size, to = from + size;
                var share = range > 0 ? Math.Max(0, Math.Min(to, c.High) - Math.Max(from, c.Low)) / range
                    : c.Low >= from && (c.Low < to || i == count - 1) ? 1 : 0;
                volumes[i] += c.Volume * share;
            }
        }
        var top = Array.IndexOf(volumes, volumes.Max());
        var (first, last, sum, target) = (top, top, volumes[top], volumes.Sum() * 0.7m);
        while (sum < target && (first > 0 || last < count - 1))
        {
            var below = first > 0 ? volumes[first - 1] : -1;
            var above = last < count - 1 ? volumes[last + 1] : -1;
            if (above >= below) sum += volumes[++last]; else sum += volumes[--first];
        }
        return new([.. volumes.Select((v, i) => new ProfileLevel(low + i * size, low + (i + 1) * size, v))], low + (top + 0.5m) * size, low + first * size, low + (last + 1) * size);
    }
}
