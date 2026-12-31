namespace SchwabMcp.Server.Analysis;

public enum LegKind { Stock, Call, Put }

/// <param name="Quantity">Contracts or shares. Negative when sold.</param>
/// <param name="Price">Paid or received per share.</param>
public sealed record PayoffLeg(LegKind Kind, decimal Quantity, decimal Price, decimal Strike = 0, DateOnly? Expiration = null, decimal Multiplier = 1)
{
    public decimal Cost => Quantity * Price * Multiplier;
    public decimal IntrinsicAt(decimal spot) => Quantity * Multiplier * Kind switch
    {
        LegKind.Call => Math.Max(0, spot - Strike),
        LegKind.Put => Math.Max(0, Strike - spot),
        _ => spot,
    };
}

/// <param name="MaxProfit">Null when there is no limit.</param>
/// <param name="MaxLoss">A positive amount. Null when there is no limit.</param>
public sealed record PayoffResult(decimal Cost, decimal? MaxProfit, decimal? MaxLoss, IReadOnlyList<decimal> BreakEvens);

/// <summary>Profit and loss at expiration. It is a straight line between strikes, so checking the corners is exact.</summary>
public static class Payoff
{
    public static decimal At(IReadOnlyCollection<PayoffLeg> legs, decimal spot) => legs.Sum(l => l.IntrinsicAt(spot) - l.Cost);

    /// <summary>Exact when every option expires on the same day. The legs must share one underlying.</summary>
    public static PayoffResult AtExpiration(IReadOnlyCollection<PayoffLeg> legs)
    {
        List<decimal> corners = [0, .. legs.Where(l => l.Kind != LegKind.Stock).Select(l => l.Strike).Distinct().Order()];
        var values = corners.Select(c => At(legs, c)).ToList();
        // Above the highest strike, only stock and calls still move.
        var slope = legs.Where(l => l.Kind != LegKind.Put).Sum(l => l.Quantity * l.Multiplier);

        var breakEvens = new List<decimal>();
        for (var i = 0; i < corners.Count; i++)
        {
            if (values[i] == 0 && (i > 0 || corners.Count == 1)) breakEvens.Add(corners[i]);
            else if (i + 1 < corners.Count && values[i] * values[i + 1] < 0)
                breakEvens.Add(corners[i] + (corners[i + 1] - corners[i]) * values[i] / (values[i] - values[i + 1]));
        }
        if (slope != 0 && values[^1] != 0 && -values[^1] / slope is > 0 and var past) breakEvens.Add(corners[^1] + past);

        return new PayoffResult(legs.Sum(l => l.Cost), slope > 0 ? null : values.Max(), slope < 0 ? null : Math.Max(0, -values.Min()), [.. breakEvens.Select(b => Math.Round(b, 4)).Distinct()]);
    }

    /// <summary>
    /// The most this combination can lose, or null when there is no limit or it can't be worked out.
    /// Bought options only count for something if they last at least as long as the sold ones, or as each other.
    /// </summary>
    public static decimal? WorstLoss(IReadOnlyCollection<PayoffLeg> legs)
    {
        var sold = legs.Where(l => l.Kind != LegKind.Stock && l.Quantity < 0).ToList();
        // Options sold for different dates can each lose at a different price, so one payoff line doesn't cover them.
        if (sold.Select(l => l.Expiration).Distinct().Count() > 1) return null;
        var until = sold.FirstOrDefault()?.Expiration ?? legs.Where(l => l.Kind != LegKind.Stock).Max(l => l.Expiration);
        var counted = legs.Select(l => until is not null && l.Kind != LegKind.Stock && l.Quantity > 0 && l.Expiration < until
            ? new PayoffLeg(LegKind.Put, l.Quantity, l.Price, 0, until, l.Multiplier) : l).ToList(); // strike 0: costs its price, pays nothing
        return AtExpiration(counted).MaxLoss;
    }
}
