using System.Text.Json.Nodes;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;

namespace SchwabMcp.Server.Trading;

/// <summary>The order would break a limit. Nothing was sent.</summary>
public sealed class OrderRefusedException(string message) : ArgumentException(message);

/// <param name="Cost">The most the order can cost or lose. For undefined risk, the value of what is sold.</param>
/// <param name="Undefined">Why the possible loss has no limit, if it doesn't.</param>
public sealed record RiskResult(decimal Cost, string? Undefined);

/// <summary>A signed amount of one instrument: held, or waiting to be sold by a working order.</summary>
public sealed record Holding(string Symbol, string UnderlyingKey, decimal Quantity)
{
    public OptionSymbol? Option { get; } = OptionSymbol.Parse(Symbol);
    public static Holding From(Position p) => new(OptionSymbol.Normalize(p.Symbol), Key(p.Underlying), p.Quantity);

    /// <summary>The same underlying is written as BRK/B, BRK.B or BRKB, and $SPX or SPX, depending on where it appears.</summary>
    public static string Key(string underlying) => string.Concat(underlying.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit));
}

/// <summary>Works out what an order can cost at worst. Where something is uncertain it assumes the worse case.</summary>
public static class OrderRisk
{
    /// <summary>Room for a market order to fill above the quoted price.</summary>
    internal const decimal StockSlippage = 1.05m, OptionSlippage = 1.25m;

    public static RiskResult Assess(OrderPlan plan, QuoteSet quotes, IReadOnlyList<Holding> held, IReadOnlyList<Holding> pendingSells)
    {
        var key = CheckInstruments(plan, quotes);
        CheckHeld(plan, held);
        if (plan.Type is "OCO" || plan is { HasExits: true, Type: "MARKET" }) plan.CheckExits(quotes.Require(plan.Legs[0].Symbol).Price);

        var cash = NetCash(plan, quotes);
        var opens = plan.Legs.Where(l => l.Opens).ToList();
        var before = Uncovered(key, held, pendingSells, []);
        var after = Uncovered(key, held, pendingSells, plan.Legs);
        // Selling shares or bought calls can leave a sold call without cover.
        if (plan.Legs.Any(l => l is { Opens: false, Buys: false }) && after > before)
            return new RiskResult(Notional(plan, quotes, cash), "it would leave calls you have sold without cover");
        if (opens.Any(l => l.Instruction == "SELL_SHORT")) return new RiskResult(Notional(plan, quotes, cash), "a short stock position can lose any amount");
        if (opens.Where(l => l is { Option: not null, Buys: false }).Select(l => l.Option!.Expiration).Distinct().Count() > 1)
            throw new OrderRefusedException("The worst-case loss of selling options with different expirations in one order can't be worked out. Place them as separate orders.");

        // A roll replaces an obligation that already exists, so only the increase counts.
        var released = Obligation(plan.Legs.Where(l => !l.Opens).Select(l => l with { Instruction = l.Buys ? "SELL_TO_OPEN" : "BUY_TO_OPEN" })) ?? 0;
        if (Obligation(opens) is { } own) return new RiskResult(Total(own - released, cash), null);

        // The order alone has an uncovered call. Shares or longer calls the user already holds may cover it.
        if (after > 0) return new RiskResult(Notional(plan, quotes, cash), "it sells calls without enough shares or bought calls to cover them");
        var soldCalls = opens.Where(l => l is { Buys: false, Option.IsCall: true }).ToList();
        var rest = Obligation(opens.Except(soldCalls)) ?? throw new OrderRefusedException("The worst-case loss of this order can't be worked out.");
        return new RiskResult(Total(rest + soldCalls.Sum(c => Width(key, held, plan.Legs, c)) - released, cash), null);
    }

    private static decimal Total(decimal risk, decimal cash) => Math.Max(0, Math.Max(cash, Math.Max(0, risk) + cash));

    private static string CheckInstruments(OrderPlan plan, QuoteSet quotes)
    {
        var keys = new HashSet<string>();
        foreach (var leg in plan.Legs)
        {
            var q = quotes.Require(leg.Symbol);
            if (q.AssetType != (leg.Option is null ? "EQUITY" : "OPTION")) throw new OrderRefusedException($"'{leg.Symbol}' is a {q.AssetType.ToLowerInvariant()}. Only stocks, ETFs and options can be traded here.");
            // Contracts changed by a split or merger don't stand for 100 shares, so their risk would be miscalculated.
            if (leg is { Option: { } o, Opens: true } && (char.IsAsciiDigit(o.Root[^1]) || q.Raw["reference"].Dec("multiplier") is { } m && m != 100))
                throw new OrderRefusedException($"'{leg.Symbol}' is a non-standard contract. Existing positions can be closed, but not opened.");
            keys.Add(Holding.Key(leg.Option is null ? leg.Symbol : q.Raw["reference"].Str("underlying") ?? leg.Option.Root));
        }
        return keys.Count == 1 ? keys.First() : throw new OrderRefusedException("All legs must be on the same underlying.");
    }

    private static void CheckHeld(OrderPlan plan, IReadOnlyList<Holding> held)
    {
        foreach (var leg in plan.Legs.Where(l => !l.Opens))
        {
            var have = held.Where(h => h.Symbol == leg.Symbol).Sum(h => h.Quantity);
            var available = leg.Buys ? Math.Max(0, -have) : Math.Max(0, have);
            if (available < leg.Quantity)
                throw new OrderRefusedException($"This closes {leg.Quantity} of '{leg.Symbol}', but the account {(available == 0 ? "has no such position" : $"only has {available:0.####}")}.");
        }
    }

    /// <summary>Money paid, or received if negative. Income only counts when a limit guarantees it.</summary>
    private static decimal NetCash(OrderPlan plan, QuoteSet quotes)
    {
        if (plan.Type is "NET_DEBIT" or "NET_CREDIT") return plan.Price!.Value * plan.Units * 100 * (plan.Type == "NET_DEBIT" ? 1 : -1);
        if (plan.Type == "NET_ZERO") return 0;
        return plan.Legs.Sum(l =>
        {
            // Proceeds from closing a position are the user's own money coming back, so they don't offset anything.
            if (!l.Buys) return l.Opens && plan.Price is { } limit ? -limit * l.Quantity * l.Multiplier : 0;
            if (plan.Price is { } most) return most * l.Quantity * l.Multiplier;
            var q = quotes.Require(l.Symbol);
            var now = Math.Max(q.Ask ?? 0, q.Price ?? 0);
            if (plan.Type == "OCO") return Math.Max(plan.StopLoss!.Value, plan.TakeProfit!.Value) * Slippage(l) * l.Quantity * l.Multiplier;
            if (now <= 0) throw new OrderRefusedException($"There is no price for '{l.Symbol}', so the cost can't be worked out. Use a limit order.");
            return Math.Max(now, plan.StopPrice ?? 0) * Slippage(l) * l.Quantity * l.Multiplier;
        });
    }

    private static decimal Slippage(PlanLeg l) => l.Option is null ? StockSlippage : OptionSlippage;

    /// <summary>The most these legs can owe, before any money paid or received. Null when unlimited.</summary>
    private static decimal? Obligation(IEnumerable<PlanLeg> legs)
    {
        var list = legs.Select(l => new PayoffLeg(l.Option is null ? LegKind.Stock : l.Option.IsCall ? LegKind.Call : LegKind.Put, l.Signed, 0, l.Option?.Strike ?? 0, l.Option?.Expiration, l.Multiplier)).ToList();
        return list.Count == 0 ? 0 : Payoff.WorstLoss(list);
    }

    private static decimal Notional(OrderPlan plan, QuoteSet quotes, decimal cash) => Math.Max(0, cash) + plan.Legs.Where(l => !l.Buys).Sum(l =>
    {
        var q = quotes.Require(l.Symbol);
        var each = l.Option is { IsCall: false } put ? put.Strike : l.Option is null ? Math.Max(q.Price ?? 0, plan.Price ?? 0) : q.Raw["quote"].Dec("underlyingPrice") ?? 0;
        return each > 0 ? each * l.Quantity * l.Multiplier : throw new OrderRefusedException($"There is no price for '{l.Symbol}', so the risk can't be worked out.");
    });

    private static List<Holding> Combine(string key, IEnumerable<Holding> held, IEnumerable<Holding> pending, IEnumerable<PlanLeg> legs) =>
        [.. held.Concat(pending).Where(h => h.UnderlyingKey == key).Concat(legs.Select(l => new Holding(l.Symbol, key, l.Signed)))
            .GroupBy(h => h.Symbol).Select(g => new Holding(g.Key, key, g.Sum(h => h.Quantity)))];

    /// <summary>
    /// Sold calls, in shares, with neither shares nor a bought call lasting at least as long behind them.
    /// </summary>
    internal static decimal Uncovered(string key, IEnumerable<Holding> held, IEnumerable<Holding> pending, IEnumerable<PlanLeg> legs)
    {
        var all = Combine(key, held, pending, legs);
        var calls = all.Where(h => h.Option is { IsCall: true }).ToList();
        decimal spare = 0, bare = 0;
        // From the latest date back, so each sold call only sees bought calls that outlast it.
        foreach (var day in calls.GroupBy(h => h.Option!.Expiration).OrderByDescending(g => g.Key))
        {
            spare += day.Where(h => h.Quantity > 0).Sum(h => h.Quantity);
            var sold = -day.Where(h => h.Quantity < 0).Sum(h => h.Quantity);
            var matched = Math.Min(spare, sold);
            spare -= matched;
            bare += sold - matched;
        }
        return Math.Max(0, bare * 100 - Math.Max(0, all.Where(h => h.Option is null).Sum(h => h.Quantity)));
    }

    /// <summary>What a sold call can owe when the holdings behind it are bought calls with a higher strike.</summary>
    private static decimal Width(string key, IReadOnlyList<Holding> held, IReadOnlyList<PlanLeg> legs, PlanLeg sold)
    {
        var all = Combine(key, held, [], legs);
        var shares = all.Where(h => h.Option is null).Sum(h => h.Quantity);
        if (shares >= 100 * -all.Where(h => h is { Option.IsCall: true, Quantity: < 0 }).Sum(h => h.Quantity)) return 0;
        var strikes = all.Where(h => h is { Option.IsCall: true, Quantity: > 0 } && h.Option.Expiration >= sold.Option!.Expiration).Select(h => h.Option!.Strike);
        return Math.Max(0, strikes.DefaultIfEmpty(0).Max() - sold.Option!.Strike) * sold.Quantity * 100;
    }

    /// <summary>What working orders could still sell. For one-cancels-other groups only one order counts.</summary>
    public static IEnumerable<Holding> PendingSells(IEnumerable<JsonObject> orders, string? exceptOrderId = null)
    {
        foreach (var o in orders)
        {
            if (exceptOrderId is not null && o.Str("orderId") == exceptOrderId) continue;
            var children = o.Items("childOrderStrategies");
            if (o.Str("orderStrategyType") == "OCO")
            {
                foreach (var h in children.Select(c => PendingSells([c], exceptOrderId).ToList()).FirstOrDefault(l => l.Count > 0) ?? []) yield return h;
                continue;
            }
            var status = o.Str("status");
            if (OrderViews.IsOpen(status))
            {
                var share = o.Dec("quantity") is > 0 and var q && o.Dec("remainingQuantity") is { } r ? r / q : 1;
                foreach (var leg in o.Items("orderLegCollection").Where(l => l.Str("instruction")?.StartsWith("SELL", StringComparison.Ordinal) is true))
                    if (leg["instrument"].Str("symbol") is { } s)
                        yield return new Holding(OptionSymbol.Normalize(s), Holding.Key(leg["instrument"].Str("underlyingSymbol") ?? OptionSymbol.Parse(s)?.Root ?? s), -(leg.Dec("quantity") ?? 0) * share);
            }
            // Exits only become active once the first order has filled.
            else if (status == "FILLED") foreach (var h in PendingSells(children, exceptOrderId)) yield return h;
        }
    }
}
