using System.Text.Json.Nodes;
using SchwabMcp.Server.Trading;

namespace SchwabMcp.UnitTests;

public sealed class OrderPlanTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 4, 15, 0, 0, TimeSpan.Zero);
    private const string C200 = "AAPL  270115C00200000", C210 = "AAPL  270115C00210000", P200 = "AAPL  270115P00200000", P190 = "AAPL  270115P00190000", FarC200 = "AAPL  270219C00200000", FarC210 = "AAPL  270219C00210000";
    private static OrderLegInput L(string symbol, string action, decimal quantity = 1) => new(symbol, action, quantity);
    private static OrderInput One(string type, string action = "buy", string symbol = "AAPL", decimal quantity = 10) => new([L(symbol, action, quantity)], type);
    private static string Json(OrderInput input) => OrderPlan.Parse(input, Now).ToJson().ToJsonString();
    private static void Same(string expected, OrderInput input) => Assert.Equal(JsonNode.Parse(expected)!.ToJsonString(), Json(input));

    [Fact]
    public void Market() => Same("""
        {"orderType":"MARKET","session":"NORMAL","duration":"DAY","orderStrategyType":"SINGLE",
         "orderLegCollection":[{"instruction":"BUY","quantity":10,"instrument":{"symbol":"AAPL","assetType":"EQUITY"}}]}
        """, One("market"));

    [Fact]
    public void Limit_until_a_date_in_all_sessions() => Same("""
        {"orderType":"LIMIT","session":"SEAMLESS","duration":"GOOD_TILL_CANCEL","orderStrategyType":"SINGLE","price":"150.10",
         "orderLegCollection":[{"instruction":"BUY","quantity":10,"instrument":{"symbol":"AAPL","assetType":"EQUITY"}}],"cancelTime":"2027-02-01T01:00:00.000Z"}
        """, One("limit") with { price = 150.1m, duration = "good till cancel", session = "seamless", cancel_date = "2027-01-31" });

    [Fact]
    public void Stop_limit_and_penny_prices() => Same("""
        {"orderType":"STOP_LIMIT","session":"NORMAL","duration":"DAY","orderStrategyType":"SINGLE","price":"0.1234","stopPrice":"0.13",
         "orderLegCollection":[{"instruction":"SELL","quantity":10,"instrument":{"symbol":"PENNY","assetType":"EQUITY"}}]}
        """, One("stop_limit", "sell", "penny") with { price = 0.1234m, stop_price = 0.13m });

    [Theory]
    [InlineData(5.0, null, "VALUE", "5")]
    [InlineData(null, 2.5, "PERCENT", "2.5")]
    public void Trailing_stop(double? amount, double? percent, string link, string offset) => Same($$$"""
        {"orderType":"TRAILING_STOP","session":"NORMAL","duration":"DAY","orderStrategyType":"SINGLE",
         "orderLegCollection":[{"instruction":"SELL","quantity":10,"instrument":{"symbol":"AAPL","assetType":"EQUITY"}}],
         "stopType":"STANDARD","stopPriceLinkBasis":"BID","stopPriceLinkType":"{{{link}}}","stopPriceOffset":{{{offset}}}}
        """, One("trailing_stop", "sell") with { trail_amount = (decimal?)amount, trail_percent = (decimal?)percent });

    [Fact]
    public void Vertical_spread() => Same("""
        {"orderType":"NET_DEBIT","session":"NORMAL","duration":"DAY","orderStrategyType":"SINGLE","price":"3.50","complexOrderStrategyType":"VERTICAL","quantity":2,
         "orderLegCollection":[{"instruction":"BUY_TO_OPEN","quantity":2,"instrument":{"symbol":"AAPL  270115C00200000","assetType":"OPTION"}},
                               {"instruction":"SELL_TO_OPEN","quantity":2,"instrument":{"symbol":"AAPL  270115C00210000","assetType":"OPTION"}}]}
        """, new([L(".AAPL270115C200", "buy_to_open", 2), L(C210, "sell_to_open", 2)], "net_debit", 3.5m));

    [Fact]
    public void Bracket() => Same("""
        {"orderType":"LIMIT","session":"NORMAL","duration":"DAY","orderStrategyType":"TRIGGER","price":"100.00",
         "orderLegCollection":[{"instruction":"BUY","quantity":10,"instrument":{"symbol":"AAPL","assetType":"EQUITY"}}],
         "childOrderStrategies":[{"orderStrategyType":"OCO","childOrderStrategies":[
           {"orderType":"LIMIT","session":"NORMAL","duration":"GOOD_TILL_CANCEL","orderStrategyType":"SINGLE","price":"120.00","orderLegCollection":[{"instruction":"SELL","quantity":10,"instrument":{"symbol":"AAPL","assetType":"EQUITY"}}]},
           {"orderType":"STOP","session":"NORMAL","duration":"GOOD_TILL_CANCEL","orderStrategyType":"SINGLE","stopPrice":"90.00","orderLegCollection":[{"instruction":"SELL","quantity":10,"instrument":{"symbol":"AAPL","assetType":"EQUITY"}}]}]}]}
        """, One("limit") with { price = 100, take_profit = 120, stop_loss = 90 });

    [Fact]
    public void One_exit_needs_no_group()
    {
        var o = OrderPlan.Parse(One("limit", "sell_to_open", P190, 1) with { price = 3, stop_loss = 6 }, Now).ToJson();
        var child = o["childOrderStrategies"]![0]!;
        Assert.Equal(("TRIGGER", "STOP", "BUY_TO_CLOSE", "6.00"), ((string)o["orderStrategyType"]!, (string)child["orderType"]!, (string)child["orderLegCollection"]![0]!["instruction"]!, (string)child["stopPrice"]!));
    }

    [Theory]
    [InlineData("AAPL", "buy", "SELL", 120, 90)]
    [InlineData("AAPL", "sell_short", "BUY_TO_COVER", 90, 120)]
    [InlineData(C200, "buy_to_open", "SELL_TO_CLOSE", 120, 90)]
    [InlineData(C200, "sell_to_open", "BUY_TO_CLOSE", 90, 120)]
    public void Exits_do_the_opposite_of_the_entry(string symbol, string action, string exit, double profit, double loss)
    {
        var plan = OrderPlan.Parse(One("limit", action, symbol, 1) with { price = 100, take_profit = (decimal)profit, stop_loss = (decimal)loss }, Now);
        var exits = plan.ToJson()["childOrderStrategies"]![0]!["childOrderStrategies"]!.AsArray();
        Assert.All(exits, e => Assert.Equal(exit, (string)e!["orderLegCollection"]![0]!["instruction"]!));
    }

    [Fact]
    public void Stocks_with_options_have_no_strategy_name() =>
        Assert.Equal("CUSTOM", (string)OrderPlan.Parse(new([L("AAPL", "buy", 100), L(C210, "sell_to_open")], "market"), Now).ToJson()["complexOrderStrategyType"]!);

    [Fact]
    public void Orders_without_exits_have_nothing_to_check() => OrderPlan.Parse(One("market"), Now).CheckExits(5);

    [Fact]
    public void One_cancels_other()
    {
        var o = OrderPlan.Parse(One("oco", "sell") with { take_profit = 120, stop_loss = 90 }, Now).ToJson();
        Assert.Equal(["orderStrategyType", "childOrderStrategies"], o.Select(p => p.Key));
        Assert.Equal(["LIMIT", "STOP"], o["childOrderStrategies"]!.AsArray().Select(c => (string)c!["orderType"]!));
    }

    [Theory]
    [InlineData(C200, "buy_to_open", C210, "sell_to_open", "VERTICAL")]
    [InlineData(C200, "sell_to_open", FarC200, "buy_to_open", "CALENDAR")]
    [InlineData(C200, "buy_to_close", FarC210, "sell_to_open", "DIAGONAL")]
    [InlineData(C200, "buy_to_open", P200, "buy_to_open", "STRADDLE")]
    [InlineData(C200, "buy_to_open", P190, "buy_to_open", "STRANGLE")]
    [InlineData(C200, "buy_to_open", P190, "sell_to_open", "CUSTOM")]
    [InlineData(C200, "buy_to_open", C210, "buy_to_open", "CUSTOM")]
    [InlineData(C200, "buy_to_open", "AAPL  270219P00200000", "buy_to_open", "CUSTOM")]
    [InlineData(C200, "buy_to_open", C210, "sell_to_open", "CUSTOM", 2)]
    public void Combinations_are_named(string a, string actionA, string b, string actionB, string name, int quantityB = 1) =>
        Assert.Equal(name, (string)OrderPlan.Parse(new([L(a, actionA), L(b, actionB, quantityB)], "market"), Now).ToJson()["complexOrderStrategyType"]!);

    [Fact]
    public void Units_come_from_the_legs()
    {
        Assert.Equal(2, OrderPlan.Parse(new([L(P190, "buy_to_open", 2), L(P200, "sell_to_open", 4), L(C210, "buy_to_open", 2)], "net_credit", 1), Now).Units);
        Assert.Equal(3, OrderPlan.Parse(new([L("AAPL", "buy", 300), L(C210, "sell_to_open", 3)], "net_debit", 190), Now).Units);
    }

    public static TheoryData<OrderInput, string> Mistakes => new()
    {
        { new([], "market"), "1 to 4 legs" },
        { new(null!, "market"), "1 to 4 legs" },
        { new([.. Enumerable.Range(1, 5).Select(i => L("A" + i, "buy"))], "market"), "1 to 4 legs" },
        { One("market", "hold"), "action for a stock" },
        { One("market", null!), "action for a stock" },
        { One("market", "sell", C200), "sell_to_open or sell_to_close" },
        { One("market", "buy", ".SPX"), "Only stocks" },
        { One("market", "buy", C200), "buy_to_open or buy_to_close" },
        { One("market", "buy", "/ES"), "Only stocks" },
        { One("market", "buy", "$SPX"), "Only stocks" },
        { One("market", quantity: 0), "whole number" },
        { One("market", quantity: -5), "whole number" },
        { One("market", quantity: 1.5m), "whole number" },
        { One("market", quantity: 1_000_001), "whole number" },
        { One("market") with { price = 5 }, "'price' doesn't apply" },
        { One("limit"), "need 'price'" },
        { One("limit") with { price = -5 }, "above 0" }, // Schwab would drop the sign and buy at 5
        { One("limit") with { price = 0 }, "above 0" },
        { One("limit") with { price = 10.123m }, "2 decimals" },
        { One("limit") with { price = 0.12345m }, "4 decimals" },
        { One("limit", "buy_to_open", C200) with { price = 0.123m }, "2 decimals" },
        { One("limit") with { price = 5, stop_price = 4 }, "'stop_price' doesn't apply" },
        { One("stop"), "need 'stop_price'" },
        { One("stop") with { stop_price = -1 }, "above 0" },
        { One("net_debit") with { price = 5 }, "order_type" },
        { One("trailing_stop", "sell"), "'trail_amount' or 'trail_percent'" },
        { One("trailing_stop", "sell") with { trail_amount = 1, trail_percent = 1 }, "'trail_amount' or 'trail_percent'" },
        { One("trailing_stop", "sell") with { trail_amount = -1 }, "above 0" },
        { One("trailing_stop", "sell") with { trail_percent = 100 }, "below 100" },
        { One("trailing_stop", "sell") with { trail_amount = 1.234m }, "2 decimals" },
        { One("trailing_stop") with { trail_amount = 1 }, "only supported for sells" },
        { One("market") with { trail_amount = 1 }, "only apply to trailing_stop" },
        { One("market") with { duration = "forever" }, "duration" },
        { One("market") with { session = "am" }, "outside the normal session" },
        { One("limit", "buy_to_open", C200) with { price = 1, session = "seamless" }, "outside the normal session" },
        { One("stop") with { stop_price = 5, duration = "fill_or_kill" }, "fill_or_kill" },
        { One("stop") with { stop_price = 5, duration = "immediate_or_cancel" }, "immediate_or_cancel" },
        { One("limit") with { price = 5, cancel_date = "2027-02-01" }, "good_till_cancel" },
        { One("limit") with { price = 5, duration = "good_till_cancel", cancel_date = "2027-08-01" }, "6 months" },
        { One("limit") with { price = 5, duration = "good_till_cancel", cancel_date = "2027-01-01" }, "6 months" },
        { One("limit") with { price = 100, take_profit = 90 }, "take_profit must be above" },
        { One("limit") with { price = 100, stop_loss = 110 }, "stop_loss below" },
        { One("market") with { take_profit = 90, stop_loss = 100 }, "long position" },
        { One("limit", "sell_to_open", P190, 1) with { price = 3, take_profit = 4 }, "short position" },
        { One("limit", "sell") with { price = 100, take_profit = 110 }, "use order_type oco" },
        { One("limit") with { price = 100, take_profit = 110, duration = "fill_or_kill" }, "good_till_cancel order" },
        { One("oco", "sell") with { take_profit = 110 }, "both" },
        { One("oco", "sell") with { stop_loss = 90 }, "both" },
        { One("oco", "sell") with { take_profit = 110, stop_loss = 90, duration = "immediate_or_cancel" }, "immediate_or_cancel" },
        { One("oco", "sell") with { take_profit = 110, stop_loss = 90, duration = "fill_or_kill" }, "fill_or_kill" },
        { One("stop_limit", "sell") with { price = 5, stop_price = 5, duration = "immediate_or_cancel" }, "immediate_or_cancel" },
        { One("stop_limit", "sell") with { price = 5, stop_price = 5, duration = "fill_or_kill" }, "fill_or_kill" },
        { One("trailing_stop", "sell") with { trail_amount = 1, duration = "immediate_or_cancel" }, "immediate_or_cancel" },
        { One("trailing_stop", "sell") with { trail_amount = 1, duration = "fill_or_kill" }, "fill_or_kill" },
        { One("trailing_stop", "sell_short") with { trail_amount = 1, stop_loss = 300 }, "good_till_cancel order" },
        { One("limit") with { price = 100, take_profit = 110, duration = "immediate_or_cancel" }, "good_till_cancel order" },
        { One("limit") with { price = 100, take_profit = 110, session = "seamless" }, "good_till_cancel order" },
        { One("oco", "buy_to_cover") with { take_profit = 110, stop_loss = 90 }, "short position" },
        { One("market", "sell_short") with { take_profit = 110, stop_loss = 90 }, "short position" },
        { One("oco") with { take_profit = 110, stop_loss = 90 }, "closes a position" },
        { One("oco", "sell") with { take_profit = 90, stop_loss = 110 }, "long position" },
        { new([L("AAPL", "buy", 100), L("MSFT", "buy", 100)], "market"), "one stock leg" },
        { new([L("AAPL", "buy", 50), L(C200, "sell_to_open")], "market"), "multiple of 100" },
        { new([L("AAPL", "sell_short", 100), L(C200, "buy_to_open")], "market"), "short stock" },
        { new([L(C200, "buy_to_open"), L(".AAPL270115C200", "sell_to_open")], "market"), "only appear in one leg" },
        { new([L(C200, "buy_to_open"), L(C210, "sell_to_open")], "limit", 1), "net_debit" },
        { new([L(C200, "buy_to_open"), L(C210, "sell_to_open")], "stop", stop_price: 1), "several legs" },
        { new([L(C200, "buy_to_open"), L(C210, "sell_to_open")], "net_zero", 1), "'price' doesn't apply" },
        { new([L(C200, "buy_to_open"), L(C210, "sell_to_open")], "net_debit", 1, take_profit: 2), "single leg" },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Mistakes_are_caught_before_anything_is_sent(OrderInput input, string message) =>
        Assert.Contains(message, Assert.ThrowsAny<ArgumentException>(() => OrderPlan.Parse(input, Now)).Message);
}
