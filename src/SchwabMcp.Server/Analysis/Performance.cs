using System.Text.Json.Nodes;
using SchwabMcp.Server.Api;

namespace SchwabMcp.Server.Analysis;

public sealed record ClosedTrade(string Symbol, DateTimeOffset Opened, DateTimeOffset Closed, decimal Quantity, decimal Profit);

/// <param name="Unmatched">Closing trades whose opening is not in the transactions, so their profit is unknown.</param>
public sealed record PerformanceReport(IReadOnlyList<ClosedTrade> Trades, decimal Fees, decimal Dividends, IReadOnlyList<string> Unmatched);

/// <summary>Realized profit from account transactions, matching the oldest purchases first.</summary>
public static class Performance
{
    private sealed record Lot(DateTimeOffset Time, decimal Quantity, decimal CashPerUnit);

    public static PerformanceReport From(IEnumerable<JsonObject> transactions, DateTimeOffset from)
    {
        var lots = new Dictionary<string, List<Lot>>();
        var (trades, unmatched) = (new List<ClosedTrade>(), new List<string>());
        decimal fees = 0, dividends = 0;
        foreach (var (t, time) in transactions.Select(t => (t, Time: DateTimeOffset.TryParse(t.Str("time") ?? t.Str("tradeDate"), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : default)).OrderBy(x => x.Time))
        {
            var counts = time >= from;
            if (t.Str("type") == "DIVIDEND_OR_INTEREST") { if (counts) dividends += t.Dec("netAmount") ?? 0; continue; }
            foreach (var item in t.Items("transferItems"))
            {
                var instrument = item["instrument"];
                if (item.Str("feeType") is not null) { if (counts) fees += Math.Abs(item.Dec("cost") ?? 0); continue; }
                var (type, symbol) = (instrument.Str("assetType"), instrument.Str("symbol"));
                // Shares moved between accounts are not trades. Options that leave without a price have expired or been exercised.
                if (symbol is null || type is null or "CURRENCY" || t.Str("type") != "TRADE" && type != "OPTION") continue;
                var amount = item.Dec("amount") ?? 0;
                if (amount == 0) continue;
                var cost = item.Dec("cost") is { } c && c != 0 ? c : -amount * (item.Dec("price") ?? 0) * (type == "OPTION" ? 100 : 1);
                // Money leaving the account means a purchase, whatever sign the amount has.
                var bought = cost != 0 ? cost < 0 : amount > 0;
                var left = bought ? Math.Abs(amount) : -Math.Abs(amount);
                var each = Math.Abs(cost / amount);
                var open = lots.TryGetValue(symbol, out var list) ? list : lots[symbol] = [];
                while (left != 0 && open.Count > 0 && Math.Sign(open[0].Quantity) != Math.Sign(left))
                {
                    var lot = open[0];
                    var matched = Math.Min(Math.Abs(left), Math.Abs(lot.Quantity));
                    var profit = matched * (lot.Quantity > 0 ? each - lot.CashPerUnit : lot.CashPerUnit - each);
                    if (counts) trades.Add(new ClosedTrade(symbol, lot.Time, time, matched, profit));
                    left -= Math.Sign(left) * matched;
                    var rest = lot.Quantity - Math.Sign(lot.Quantity) * matched;
                    if (rest == 0) open.RemoveAt(0); else open[0] = lot with { Quantity = rest };
                }
                if (left == 0) continue;
                if (item.Str("positionEffect") == "CLOSING") { if (counts) unmatched.Add(symbol); }
                else open.Add(new Lot(time, left, each));
            }
        }
        return new(trades, fees, dividends, [.. unmatched.Distinct()]);
    }
}
