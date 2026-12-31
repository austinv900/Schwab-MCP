using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Tools;

namespace SchwabMcp.Server.Trading;

public sealed record OrderLegInput(
    [property: Description("Stock symbol, or an option symbol from get_option_chain.")] string symbol,
    [property: Description("Stocks: buy, sell, sell_short, buy_to_cover. Options: buy_to_open, sell_to_open, buy_to_close, sell_to_close.")] string action,
    [property: Description("Shares or contracts, whole numbers.")] decimal quantity);

public sealed record OrderInput(
    [property: Description("One leg, or up to four for a combination on one underlying.")] OrderLegInput[] legs,
    [property: Description("One leg: market, limit, stop, stop_limit, trailing_stop (sells only), or oco to protect a position with take_profit and stop_loss. Several legs: net_debit, net_credit, net_zero or market.")] string order_type,
    [property: Description("Limit price per share. For several legs, the net price per share, always positive.")] decimal? price = null,
    [property: Description("Trigger price for stop and stop_limit.")] decimal? stop_price = null,
    [property: Description("Trailing stop distance in dollars.")] decimal? trail_amount = null,
    [property: Description("Trailing stop distance in percent.")] decimal? trail_percent = null,
    [property: Description("day, good_till_cancel, immediate_or_cancel or fill_or_kill.")] string duration = "day",
    [property: Description("normal, am (pre-market), pm (after hours) or seamless (all sessions). Only stock limit orders can use the last three.")] string session = "normal",
    [property: Description("Last day for a good_till_cancel order, like 2027-01-31, at most 6 months ahead.")] string? cancel_date = null,
    [property: Description("With an opening order: also places an exit at this profit price once it fills.")] decimal? take_profit = null,
    [property: Description("With an opening order: also places a stop at this price once it fills.")] decimal? stop_loss = null);

public sealed record PlanLeg(string Symbol, OptionSymbol? Option, string Instruction, int Quantity)
{
    public bool Buys => Instruction.StartsWith("BUY", StringComparison.Ordinal);
    public bool Opens => Instruction is "BUY" or "SELL_SHORT" or "BUY_TO_OPEN" or "SELL_TO_OPEN";
    public decimal Signed => Buys ? Quantity : -Quantity;
    public int Multiplier => Option is null ? 1 : 100;

    public PlanLeg Reversed() => this with
    {
        Instruction = Instruction switch { "BUY" => "SELL", "SELL_SHORT" => "BUY_TO_COVER", "BUY_TO_OPEN" => "SELL_TO_CLOSE", "SELL_TO_OPEN" => "BUY_TO_CLOSE", _ => throw new InvalidOperationException() },
    };

    public JsonObject ToJson() => new()
    {
        ["instruction"] = Instruction, ["quantity"] = Quantity, ["instrument"] = new JsonObject { ["symbol"] = Symbol, ["assetType"] = Option is null ? "EQUITY" : "OPTION" },
    };
}

/// <summary>
/// An order that has passed every check that needs no market data. Schwab silently ignores some mistakes, such as the sign of a price
/// or a cancel date on a day order, so nothing questionable may get past this point.
/// </summary>
public sealed record OrderPlan(IReadOnlyList<PlanLeg> Legs, string Type, decimal? Price, decimal? StopPrice, decimal? TrailAmount, decimal? TrailPercent,
    string Duration, string Session, DateTimeOffset? CancelTime, decimal? TakeProfit, decimal? StopLoss)
{
    private static readonly string[] SingleTypes = ["MARKET", "LIMIT", "STOP", "STOP_LIMIT", "TRAILING_STOP", "OCO"], NetTypes = ["MARKET", "NET_DEBIT", "NET_CREDIT", "NET_ZERO"];

    public bool IsCombination => Legs.Count > 1;
    public bool HasExits => Type != "OCO" && (TakeProfit ?? StopLoss) is not null;

    /// <summary>How many times the smallest version of the combination is traded. The net price applies to each.</summary>
    public int Units => Legs.Select(l => l.Option is null && IsCombination ? l.Quantity / 100 : l.Quantity).Aggregate(Gcd);
    private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

    public static OrderPlan Parse(OrderInput input, DateTimeOffset now)
    {
        if (input.legs is not { Length: >= 1 and <= 4 }) throw new ArgumentException("An order needs from 1 to 4 legs.");
        var legs = input.legs.Select(ParseLeg).ToList();
        var combination = legs.Count > 1;
        if (legs.Select(l => l.Symbol).Distinct().Count() < legs.Count) throw new ArgumentException("Each symbol can only appear in one leg.");
        if (combination)
        {
            if (legs.Count(l => l.Option is null) > 1) throw new ArgumentException("A combination can have at most one stock leg.");
            if (legs.Any(l => l.Option is null && l.Quantity % 100 != 0)) throw new ArgumentException("The stock leg of a combination must be a multiple of 100 shares.");
            if (legs.Any(l => l.Instruction is "SELL_SHORT" or "BUY_TO_COVER")) throw new ArgumentException("Combinations with short stock are not supported.");
        }

        var typeName = input.order_type.Trim().ToUpperInvariant().Replace(' ', '_').Replace('-', '_');
        if (combination && typeName == "LIMIT") throw new ArgumentException("For several legs use net_debit (you pay) or net_credit (you receive) instead of limit.");
        var type = ToolSupport.Choice(typeName, combination ? "order_type for several legs" : "order_type for one leg", combination ? NetTypes : SingleTypes);
        var duration = ToolSupport.Choice(input.duration, "duration", "DAY", "GOOD_TILL_CANCEL", "IMMEDIATE_OR_CANCEL", "FILL_OR_KILL");
        var session = ToolSupport.Choice(input.session, "session", "NORMAL", "AM", "PM", "SEAMLESS");
        var stock = legs.All(l => l.Option is null);

        var price = Required(input.price, "price", type is "LIMIT" or "STOP_LIMIT" or "NET_DEBIT" or "NET_CREDIT", type, stock);
        var stop = Required(input.stop_price, "stop_price", type is "STOP" or "STOP_LIMIT", type, stock);
        if (type == "TRAILING_STOP")
        {
            if (input.trail_amount is null == input.trail_percent is null) throw new ArgumentException("A trailing stop needs either 'trail_amount' or 'trail_percent'.");
            if (input.trail_amount is <= 0 || input.trail_percent is <= 0 or >= 100) throw new ArgumentException("The trailing distance must be above 0, and below 100 percent.");
            if (input.trail_amount is { } t && decimal.Round(t, 2) != t || input.trail_percent is { } p && decimal.Round(p, 2) != p) throw new ArgumentException("The trailing distance can have at most 2 decimals.");
            // The sign Schwab expects for buys could not be confirmed, and a wrong guess would trigger the order at once.
            if (legs[0].Buys) throw new ArgumentException("Trailing stops are only supported for sells.");
        }
        else if ((input.trail_amount ?? input.trail_percent) is not null) throw new ArgumentException("'trail_amount' and 'trail_percent' only apply to trailing_stop orders.");

        if (session != "NORMAL" && (type != "LIMIT" || !stock)) throw new ArgumentException("Only stock limit orders can trade outside the normal session.");
        if (duration == "FILL_OR_KILL" && type is "STOP" or "STOP_LIMIT" or "TRAILING_STOP" or "OCO") throw new ArgumentException("Stop orders can't be fill_or_kill.");
        if (duration == "IMMEDIATE_OR_CANCEL" && type is "STOP" or "STOP_LIMIT" or "TRAILING_STOP" or "OCO") throw new ArgumentException("Stop orders can't be immediate_or_cancel.");

        DateTimeOffset? cancel = null;
        if (ToolSupport.ParseDay(input.cancel_date, "cancel_date") is { } day)
        {
            // Schwab accepts a cancel date on other durations but ignores it.
            if (duration != "GOOD_TILL_CANCEL") throw new ArgumentException("'cancel_date' only works with good_till_cancel.");
            var today = MarketTime.Day(now);
            if (day < today || day > today.AddMonths(6)) throw new ArgumentException("'cancel_date' must be from today to 6 months ahead.");
            cancel = MarketTime.At(day, new TimeOnly(20, 0));
        }

        var profit = input.take_profit is { } tp ? CheckPrice(tp, "take_profit", stock) : (decimal?)null;
        var loss = input.stop_loss is { } sl ? CheckPrice(sl, "stop_loss", stock) : (decimal?)null;
        var plan = new OrderPlan(legs, type, price, stop, input.trail_amount, input.trail_percent, duration, session, cancel, profit, loss);
        if (type == "OCO")
        {
            if (profit is null || loss is null) throw new ArgumentException("An oco order needs both 'take_profit' and 'stop_loss'.");
            if (legs[0].Opens) throw new ArgumentException("An oco order closes a position. To open one with exits, use a normal order with take_profit and stop_loss.");
            plan.CheckExits(null);
        }
        else if (plan.HasExits)
        {
            if (combination) throw new ArgumentException("take_profit and stop_loss only work with a single leg.");
            if (!legs[0].Opens) throw new ArgumentException("take_profit and stop_loss belong to an opening order. To protect a position you hold, use order_type oco.");
            if (type == "TRAILING_STOP" || session != "NORMAL" || duration is "IMMEDIATE_OR_CANCEL" or "FILL_OR_KILL") throw new ArgumentException("take_profit and stop_loss need a normal-session day or good_till_cancel order.");
            plan.CheckExits(price ?? stop);
        }
        return plan;
    }

    /// <summary>An exit on the wrong side of the price would trade immediately.</summary>
    public void CheckExits(decimal? reference)
    {
        if ((TakeProfit ?? StopLoss) is null) return;
        var isLong = Type == "OCO" ? !Legs[0].Buys : Legs[0].Buys;
        decimal? high = isLong ? TakeProfit : StopLoss, low = isLong ? StopLoss : TakeProfit;
        if (high <= low || high <= reference || low >= reference)
            throw new ArgumentException(isLong ? "For a long position, take_profit must be above the price and stop_loss below it." : "For a short position, take_profit must be below the price and stop_loss above it.");
    }

    private static PlanLeg ParseLeg(OrderLegInput l)
    {
        var symbol = ToolSupport.Symbol(l.symbol);
        var option = OptionSymbol.Parse(symbol);
        if (option is null && symbol[0] is '/' or '$' or '.') throw new ArgumentException($"'{symbol}' can't be traded here. Only stocks, ETFs and options can.");
        var action = (l.action ?? "").Trim().ToUpperInvariant().Replace(' ', '_').Replace('-', '_');
        if (option is not null && action is "BUY" or "SELL") throw new ArgumentException($"For options say {action.ToLowerInvariant()}_to_open or {action.ToLowerInvariant()}_to_close.");
        action = option is null ? ToolSupport.Choice(action, "action for a stock", "BUY", "SELL", "SELL_SHORT", "BUY_TO_COVER")
            : ToolSupport.Choice(action, "action for an option", "BUY_TO_OPEN", "SELL_TO_OPEN", "BUY_TO_CLOSE", "SELL_TO_CLOSE");
        var most = option is null ? 1_000_000 : 10_000;
        if (l.quantity < 1 || l.quantity > most || l.quantity != decimal.Truncate(l.quantity)) throw new ArgumentException($"'quantity' must be a whole number from 1 to {most}.");
        return new PlanLeg(symbol, option, action, (int)l.quantity);
    }

    private static decimal? Required(decimal? value, string name, bool needed, string type, bool stock)
    {
        if (!needed) return value is null ? null : throw new ArgumentException($"'{name}' doesn't apply to {type.ToLowerInvariant()} orders. Leave it out, or choose another order_type.");
        return CheckPrice(value ?? throw new ArgumentException($"{type.ToLowerInvariant()} orders need '{name}'."), name, stock);
    }

    private static decimal CheckPrice(decimal price, string name, bool stock)
    {
        if (price <= 0 || price > 1_000_000) throw new ArgumentException($"'{name}' must be above 0.");
        var decimals = stock && price < 1 ? 4 : 2;
        return decimal.Round(price, decimals) == price ? price : throw new ArgumentException($"'{name}' can have at most {decimals} decimals.");
    }

    // ---------- Schwab's format ----------

    public JsonObject ToJson()
    {
        if (Type == "OCO") return Exits(Legs[0]);
        var order = Body(Type, Legs, Duration, Session, Price, StopPrice);
        if (CancelTime is { } c) order["cancelTime"] = c.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        if (Type == "TRAILING_STOP")
        {
            order["stopType"] = "STANDARD";
            order["stopPriceLinkBasis"] = "BID";
            order["stopPriceLinkType"] = TrailAmount is null ? "PERCENT" : "VALUE";
            order["stopPriceOffset"] = TrailAmount ?? TrailPercent;
        }
        if (HasExits)
        {
            order["orderStrategyType"] = "TRIGGER";
            order["childOrderStrategies"] = new JsonArray(Exits(Legs[0].Reversed()));
        }
        return order;
    }

    /// <summary>Exits last until cancelled: a day order would leave the position unprotected tomorrow.</summary>
    private JsonObject Exits(PlanLeg leg)
    {
        var profit = TakeProfit is null ? null : Body("LIMIT", [leg], "GOOD_TILL_CANCEL", "NORMAL", TakeProfit, null);
        var loss = StopLoss is null ? null : Body("STOP", [leg], "GOOD_TILL_CANCEL", "NORMAL", null, StopLoss);
        return profit is null ? loss! : loss is null ? profit : new JsonObject { ["orderStrategyType"] = "OCO", ["childOrderStrategies"] = new JsonArray(profit, loss) };
    }

    private JsonObject Body(string type, IReadOnlyList<PlanLeg> legs, string duration, string session, decimal? price, decimal? stop)
    {
        var order = new JsonObject { ["orderType"] = type, ["session"] = session, ["duration"] = duration, ["orderStrategyType"] = "SINGLE" };
        if (price is { } p) order["price"] = Money(p);
        if (stop is { } s) order["stopPrice"] = Money(s);
        if (legs.Count > 1)
        {
            order["complexOrderStrategyType"] = StrategyName(legs);
            order["quantity"] = Units;
        }
        order["orderLegCollection"] = new JsonArray([.. legs.Select(l => (JsonNode)l.ToJson())]);
        return order;
    }

    private static string Money(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);

    internal static string StrategyName(IReadOnlyList<PlanLeg> legs)
    {
        if (legs is not [{ Option: { } a } x, { Option: { } b } y] || x.Quantity != y.Quantity) return "CUSTOM";
        if (a.IsCall != b.IsCall) return x.Buys == y.Buys && a.Expiration == b.Expiration ? a.Strike == b.Strike ? "STRADDLE" : "STRANGLE" : "CUSTOM";
        if (x.Buys == y.Buys) return "CUSTOM";
        return a.Expiration == b.Expiration ? "VERTICAL" : a.Strike == b.Strike ? "CALENDAR" : "DIAGONAL";
    }
}
