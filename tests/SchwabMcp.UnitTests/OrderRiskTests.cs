using System.Text.Json.Nodes;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Trading;

namespace SchwabMcp.UnitTests;

public sealed class OrderRiskTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 4, 15, 0, 0, TimeSpan.Zero);

    /// <summary>Near options expire January 15th, far ones February 19th. Every option is quoted 4.90 / 5.00, the stock 199.90 / 200.</summary>
    private static string C(int strike, bool far = false) => Option('C', strike, far);
    private static string P(int strike, bool far = false) => Option('P', strike, far);
    private static string Option(char type, int strike, bool far) => new OptionSymbol("AAPL", far ? new(2027, 2, 19) : new(2027, 1, 15), type == 'C', strike).ToString();
    private static OrderLegInput L(string symbol, string action, decimal quantity = 1) => new(symbol, action, quantity);
    private static Holding H(string symbol, decimal quantity) => new(symbol, "AAPL", quantity);

    private static Quote QuoteFor(string symbol) => new(symbol, OptionSymbol.Parse(symbol) is { } o
        ? new JsonObject { ["assetMainType"] = "OPTION", ["quote"] = new JsonObject { ["bidPrice"] = 4.9m, ["askPrice"] = 5m, ["lastPrice"] = 5m, ["underlyingPrice"] = 200m }, ["reference"] = new JsonObject { ["underlying"] = o.Root.TrimEnd('1'), ["multiplier"] = 100 } }
        : new JsonObject { ["assetMainType"] = "EQUITY", ["quote"] = new JsonObject { ["bidPrice"] = 199.9m, ["askPrice"] = 200m, ["lastPrice"] = 200m } });

    private static RiskResult Assess(OrderInput input, Holding[]? held = null, Holding[]? pending = null, Func<string, Quote>? quote = null)
    {
        var plan = OrderPlan.Parse(input, Now);
        var found = plan.Legs.ToDictionary(l => l.Symbol, l => (quote ?? QuoteFor)(l.Symbol));
        return OrderRisk.Assess(plan, new QuoteSet(found, []), held ?? [], pending ?? []);
    }

    private static decimal Cost(OrderInput input, params Holding[] held)
    {
        var r = Assess(input, held);
        Assert.Null(r.Undefined);
        return r.Cost;
    }

    private static string Refused(OrderInput input, params Holding[] held) => Assert.Throws<OrderRefusedException>(() => Assess(input, held)).Message;

    [Fact]
    public void Buying_costs_the_limit_or_the_ask_with_room_to_slip()
    {
        Assert.Equal(1500, Cost(new([L("AAPL", "buy", 10)], "limit", 150)));
        Assert.Equal(2100, Cost(new([L("AAPL", "buy", 10)], "market")));
        Assert.Equal(2310, Cost(new([L("AAPL", "buy", 10)], "stop", stop_price: 220)));
        Assert.Equal(2210, Cost(new([L("AAPL", "buy", 10)], "stop_limit", 221, 220)));
        Assert.Equal(500, Cost(new([L(C(200), "buy_to_open")], "limit", 5)));
        Assert.Equal(1250, Cost(new([L(C(200), "buy_to_open", 2)], "market")));
        Assert.Equal(2100, Cost(new([L("AAPL", "buy", 10)], "market", take_profit: 250, stop_loss: 180)));
    }

    [Fact]
    public void Spreads_cost_their_worst_case()
    {
        Assert.Equal(600, Cost(new([L(C(200), "buy_to_open", 2), L(C(210), "sell_to_open", 2)], "net_debit", 3)));
        Assert.Equal(700, Cost(new([L(C(200), "sell_to_open"), L(C(210), "buy_to_open")], "net_credit", 3)));
        Assert.Equal(800, Cost(new([L(P(180), "buy_to_open"), L(P(190), "sell_to_open"), L(C(210), "sell_to_open"), L(C(220), "buy_to_open")], "net_credit", 2)));
        Assert.Equal(19_500, Cost(new([L(P(200), "sell_to_open")], "limit", 5)));
        Assert.Equal(19_700, Cost(new([L("AAPL", "buy", 100), L(C(210), "sell_to_open")], "net_debit", 197)));
        Assert.Equal(300, Cost(new([L(C(200), "sell_to_open"), L(C(200, far: true), "buy_to_open")], "net_debit", 3)));
        Assert.Equal(0, Cost(new([L(C(200), "sell_to_open"), L(C(200, far: true), "buy_to_open")], "net_zero")));
    }

    [Fact]
    public void Income_from_a_market_order_is_not_counted_on()
    {
        Assert.Equal(20_000, Cost(new([L(P(200), "sell_to_open")], "market")));
        Assert.Equal(1000 + 625, Cost(new([L(C(200), "sell_to_open"), L(C(210), "buy_to_open")], "market")));
    }

    [Fact]
    public void Uncovered_calls_and_short_stock_have_no_limit()
    {
        var naked = Assess(new([L(C(210), "sell_to_open")], "limit", 5));
        Assert.Contains("without enough shares", naked.Undefined);
        Assert.Equal(20_000, naked.Cost);
        Assert.Contains("short stock", Assess(new([L("AAPL", "sell_short", 10)], "limit", 210)).Undefined);
        Assert.NotNull(Assess(new([L(C(200), "sell_to_open"), L(P(200), "sell_to_open")], "net_credit", 10)).Undefined);
        Assert.NotNull(Assess(new([L(C(200), "buy_to_open"), L(C(210), "sell_to_open", 2)], "net_zero")).Undefined);
        // A bought call that ends first is no cover.
        Assert.NotNull(Assess(new([L(C(200), "buy_to_open"), L(C(200, far: true), "sell_to_open")], "net_credit", 1)).Undefined);
    }

    [Fact]
    public void Shares_cover_calls_but_only_once()
    {
        OrderInput sell = new([L(C(210), "sell_to_open")], "limit", 5);
        Assert.Equal(0, Cost(sell, H("AAPL", 100)));
        Assert.NotNull(Assess(sell, [H("AAPL", 99)]).Undefined);
        Assert.NotNull(Assess(sell, [H("AAPL", 100), H(C(220), -1)]).Undefined);
        Assert.Equal(0, Cost(sell, H("AAPL", 200), H(C(220), -1)));
        // A working order to sell the shares, or to sell another call against them, uses them up.
        Assert.NotNull(Assess(sell, [H("AAPL", 100)], [H("AAPL", -100)]).Undefined);
        Assert.NotNull(Assess(sell, [H("AAPL", 100)], [H(C(230), -1)]).Undefined);
        // Shares in something else are no cover.
        Assert.NotNull(Assess(sell, [new Holding("MSFT", "MSFT", 100)]).Undefined);
    }

    [Fact]
    public void A_held_call_covers_a_sold_one_at_the_cost_of_the_difference_in_strikes()
    {
        OrderInput sell = new([L(C(210), "sell_to_open")], "limit", 5);
        Assert.Equal(0, Cost(sell, H(C(200, far: true), 1)));
        Assert.Equal(500, Cost(sell, H(C(220), 1)));
        Assert.NotNull(Assess(new([L(C(210, far: true), "sell_to_open")], "limit", 5), [H(C(200), 1)]).Undefined);
    }

    [Fact]
    public void A_strangle_over_shares_still_counts_its_put() =>
        Assert.Equal(19_000 - 800, Cost(new([L(C(210), "sell_to_open"), L(P(190), "sell_to_open")], "net_credit", 8), H("AAPL", 100)));

    [Fact]
    public void Closing_needs_the_position()
    {
        Assert.Equal(0, Cost(new([L("AAPL", "sell", 100)], "market"), H("AAPL", 100)));
        Assert.Contains("only has 50", Refused(new([L("AAPL", "sell", 100)], "market"), H("AAPL", 50)));
        Assert.Contains("no such position", Refused(new([L("AAPL", "sell", 1)], "market")));
        Assert.Contains("no such position", Refused(new([L(C(200), "sell_to_close")], "market"), H(C(200), -1)));
        Assert.Contains("no such position", Refused(new([L(C(200), "buy_to_close")], "market"), H(C(200), 1)));
        Assert.Contains("no such position", Refused(new([L("AAPL", "buy_to_cover", 1)], "market"), H("AAPL", 5)));
        Assert.Equal(625, Cost(new([L(C(200), "buy_to_close")], "market"), H(C(200), -1)));
        Assert.Equal(1050, Cost(new([L("AAPL", "buy_to_cover", 5)], "market"), H("AAPL", -5)));
        Assert.Equal(1155, Cost(new([L("AAPL", "buy_to_cover", 5)], "oco", take_profit: 180, stop_loss: 220), H("AAPL", -5)));
    }

    [Fact]
    public void Removing_the_cover_of_a_sold_call_is_undefined_risk()
    {
        Assert.Contains("without cover", Assess(new([L("AAPL", "sell", 100)], "market"), [H("AAPL", 100), H(C(210), -1)]).Undefined);
        Assert.Contains("without cover", Assess(new([L(C(220), "sell_to_close")], "market"), [H(C(210), -1), H(C(220), 1)]).Undefined);
        Assert.NotNull(Assess(new([L("AAPL", "sell", 100)], "market"), [H("AAPL", 100)], [H(C(210), -1)]).Undefined);
        // Both sides together are fine, and so is selling what isn't needed as cover.
        Assert.Equal(625, Cost(new([L(C(210), "buy_to_close"), L(C(220), "sell_to_close")], "market"), H(C(210), -1), H(C(220), 1)));
        Assert.Equal(0, Cost(new([L("AAPL", "sell", 100)], "market"), H("AAPL", 200), H(C(210), -1)));
        // An uncovered call that was already there doesn't block selling something else.
        Assert.Equal(0, Cost(new([L(P(190), "sell_to_close")], "market"), H(P(190), 1), H(C(210), -1)));
    }

    [Fact]
    public void Rolls_only_count_the_added_risk()
    {
        Assert.Equal(0, Cost(new([L(P(200), "buy_to_close"), L(P(200, far: true), "sell_to_open")], "net_credit", 2), H(P(200), -1)));
        Assert.Equal(200, Cost(new([L(P(200), "buy_to_close"), L(P(200, far: true), "sell_to_open")], "net_debit", 2), H(P(200), -1)));
        Assert.Equal(900, Cost(new([L(P(200), "buy_to_close"), L(P(210, far: true), "sell_to_open")], "net_credit", 1), H(P(200), -1)));
        Assert.Equal(0, Cost(new([L(C(200), "buy_to_close"), L(C(210, far: true), "sell_to_open")], "net_credit", 1), H("AAPL", 100), H(C(200), -1)));
        Assert.NotNull(Assess(new([L(C(200), "buy_to_close"), L(C(210, far: true), "sell_to_open")], "net_credit", 1), [H(C(200), -1)]).Undefined);
        Assert.Equal(100, Cost(new([L(C(200), "sell_to_close"), L(C(200, far: true), "buy_to_open")], "net_debit", 1), H(C(200), 1)));
    }

    [Fact]
    public void What_cannot_be_worked_out_is_refused()
    {
        Assert.Contains("different expirations", Refused(new([L(P(200), "sell_to_open"), L(P(200, far: true), "sell_to_open")], "net_credit", 9)));
        OrderInput buy = new([L("AAPL", "buy")], "market");
        Quote Raw(string s, string json) => new(s, (JsonObject)JsonNode.Parse(json)!);
        Assert.Contains("no price", Assert.Throws<OrderRefusedException>(() => Assess(buy, quote: s => Raw(s, """{"assetMainType":"EQUITY"}"""))).Message);
        Assert.Contains("mutual_fund", Assert.Throws<OrderRefusedException>(() => Assess(buy, quote: s => Raw(s, """{"assetMainType":"MUTUAL_FUND"}"""))).Message);
        Assert.Contains("no price", Assert.Throws<OrderRefusedException>(() => Assess(new([L(C(200), "sell_to_open")], "market"), quote: s => Raw(s, """{"assetMainType":"OPTION"}"""))).Message);
        Assert.Contains("no quote", Assert.ThrowsAny<ArgumentException>(() => OrderRisk.Assess(OrderPlan.Parse(buy, Now), new QuoteSet(new Dictionary<string, Quote>(), ["AAPL"]), [], [])).Message);
    }

    [Fact]
    public void Adjusted_contracts_can_be_closed_but_not_opened()
    {
        const string adjusted = "AAPL1 270115C00200000";
        Assert.Contains("non-standard", Refused(new([L(adjusted, "buy_to_open")], "limit", 1)));
        Assert.Equal(0, Cost(new([L(adjusted, "sell_to_close")], "limit", 1), H(adjusted, 1)));
        Assert.Contains("non-standard", Assert.Throws<OrderRefusedException>(() => Assess(new([L(C(200), "buy_to_open")], "limit", 1), quote: s =>
        {
            var q = QuoteFor(s);
            q.Raw["reference"]!["multiplier"] = 10;
            return q;
        })).Message);
    }

    [Fact]
    public void Legs_must_share_an_underlying() =>
        Assert.Contains("same underlying", Refused(new([L(C(200), "buy_to_open"), L("MSFT  270115C00200000", "buy_to_open")], "net_debit", 5)));

    [Fact]
    public void Exits_are_checked_against_the_market()
    {
        Assert.Throws<ArgumentException>(() => Assess(new([L("AAPL", "buy")], "market", take_profit: 190)));
        Assert.Throws<ArgumentException>(() => Assess(new([L("AAPL", "sell")], "oco", take_profit: 300, stop_loss: 210), [H("AAPL", 1)]));
    }

    [Fact]
    public void Underlyings_match_however_they_are_written() =>
        Assert.Single(new[] { "BRK/B", "BRK.B", "BRKB", "brk b" }.Select(Holding.Key).Distinct());

    [Fact]
    public void Working_orders_count_what_they_could_still_sell()
    {
        static JsonObject Order(string id, string status, string instruction, string symbol, decimal quantity, decimal? remaining = null, params JsonObject[] children) => new()
        {
            ["orderId"] = id, ["status"] = status, ["orderStrategyType"] = children.Length > 0 ? "TRIGGER" : "SINGLE", ["quantity"] = quantity, ["remainingQuantity"] = remaining ?? quantity,
            ["orderLegCollection"] = new JsonArray(new JsonObject { ["instruction"] = instruction, ["quantity"] = quantity, ["instrument"] = new JsonObject { ["symbol"] = symbol } }),
            ["childOrderStrategies"] = new JsonArray([.. children]),
        };
        static JsonObject Oco(params JsonObject[] children) => new() { ["orderStrategyType"] = "OCO", ["childOrderStrategies"] = new JsonArray([.. children]) };
        static decimal Pending(params JsonObject[] orders) => OrderRisk.PendingSells(orders, "9").Sum(h => h.Quantity);

        Assert.Equal(-100, Pending(Order("1", "WORKING", "SELL", "AAPL", 100)));
        Assert.Equal(-25, Pending(Order("1", "WORKING", "SELL", "AAPL", 100, 25)));
        Assert.Equal(0, Pending(Order("1", "WORKING", "BUY", "AAPL", 100), Order("2", "CANCELED", "SELL", "AAPL", 100), Order("9", "WORKING", "SELL", "AAPL", 100)));
        // A group that only buys, and orders with missing numbers, which count in full.
        Assert.Equal(0, Pending(Oco(Order("1", "WORKING", "BUY_TO_COVER", "AAPL", 100))));
        var bare = Order("1", "WORKING", "SELL", "AAPL", 100);
        bare.Remove("remainingQuantity");
        Assert.Equal(-100, Pending(bare));
        bare.Remove("quantity");
        Assert.Equal(-100, Pending(bare));
        Assert.Equal(-100, Pending(Oco(Order("1", "WORKING", "SELL", "AAPL", 100), Order("2", "WORKING", "SELL", "AAPL", 100))));
        Assert.Equal(0, Pending(Order("1", "WORKING", "BUY", "AAPL", 100, null, Order("2", "AWAITING_PARENT_ORDER", "SELL", "AAPL", 100))));
        Assert.Equal(-100, Pending(Order("1", "FILLED", "BUY", "AAPL", 100, 0, Oco(Order("2", "WORKING", "SELL", "AAPL", 100), Order("3", "WORKING", "SELL", "AAPL", 100)))));
        Assert.Equal(new Holding(C(210), "AAPL", -1), Assert.Single(OrderRisk.PendingSells([Order("1", "WORKING", "SELL_TO_OPEN", C(210), 1)])));
    }
}
