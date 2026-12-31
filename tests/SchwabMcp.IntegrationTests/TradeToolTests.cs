using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Client;
using SchwabMcp.FakeSchwab;
using SchwabMcp.Server.Storage;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class TradeToolTests
{
    private const string Orders = "/trader/v1/accounts/HASHALICE1/orders";
    private static readonly string[] TradingTools = ["preview_order", "place_order", "replace_order", "cancel_order", "close_position", "roll_option_position"];
    private static object Buy(decimal quantity = 1, decimal price = 100, string symbol = "F") => new { legs = new[] { new { symbol, action = "buy", quantity } }, order_type = "limit", price };
    private static string Opt(char type, decimal strike, int expiry = 1) => FakeMarket.OptionSymbol("AAPL", FakeMarket.Expiry(expiry), type, strike);
    private static List<(string Action, string Status, string? Key)> Log(Harness h) =>
        h.Service<Database>().Query("SELECT action, status, idempotency_key FROM order_log ORDER BY id", r => (r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
    private static List<FakeCall> Sent(Harness h) => [.. h.State.Calls.Where(c => c.Method is "POST" or "PUT" or "DELETE" && c.Path.Contains("/orders"))];

    [Fact]
    public async Task Trading_tools_exist_only_where_trading_is_allowed()
    {
        async Task<string[]> Tools(Harness h, bool trade) => [.. (await (await h.ConnectAsAsync(trade: trade)).ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).Intersect(TradingTools)];
        await using (var h = await StartAsync())
        {
            Assert.Equal(6, (await Tools(h, true)).Length);
            Assert.Empty(await Tools(h, false));
        }
        await using (var h = await StartAsync(settings: ("READ_ONLY", "true"))) Assert.Empty(await Tools(h, true));
        await using (var h = await StartAsync(settings: ("MAX_ORDER_COST_USD", ""))) Assert.Empty(await Tools(h, true));
    }

    [Fact]
    public async Task Read_only_clients_cannot_trade_even_by_name()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync(trade: false);
        foreach (var (tool, args) in new (string, object)[]
        {
            ("place_order", new { order = Buy() }), ("preview_order", new { order = Buy() }), ("cancel_order", new { order_id = "1" }), ("replace_order", new { order_id = "1", price = 1 }),
            ("close_position", new { symbol = "AAPL" }), ("roll_option_position", new { symbol = Opt('C', 200), order_type = "market", new_strike = 210 }),
        })
            await Assert.ThrowsAnyAsync<Exception>(async () => await c.CallAsync(tool, args));
        Assert.Empty(Sent(h));
    }

    [Fact]
    public async Task Placing_sends_the_order_once_and_reports_its_state()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("place_order", new { order = Buy(10, 9.5m) });
        Assert.Equal(("accepted", "WORKING", 95m, "****2345"), ((string)r["status"]!, (string)r["order"]!["status"]!, (decimal)r["worst_case_cost"]!, (string)r["order"]!["account"]!));
        Assert.Equal("""{"orderType":"LIMIT","session":"NORMAL","duration":"DAY","orderStrategyType":"SINGLE","price":"9.50","orderLegCollection":[{"instruction":"BUY","quantity":10,"instrument":{"symbol":"F","assetType":"EQUITY"}}]}""",
            Assert.Single(Sent(h)).Body!.ToJsonString());
        Assert.Equal((string)r["order_id"]!, (string)(await c.CallAsync("get_order", new { order_id = r["order_id"] }))["order_id"]!);
        Assert.Equal([("place", "accepted", null)], Log(h));
    }

    [Fact]
    public async Task The_lower_of_both_limits_applies()
    {
        await using var h = await StartAsync(settings: ("MAX_ORDER_COST_USD", "500"));
        var normal = await h.ConnectAsAsync();
        Assert.Contains("limit of $500", await normal.FailAsync("place_order", new { order = Buy(51, 10) }));
        await normal.CallAsync("place_order", new { order = Buy(50, 10) });
        var careful = await h.ConnectAsAsync(extra: ("max_order_cost", "100"));
        Assert.Contains("limit of $100", await careful.FailAsync("place_order", new { order = Buy(11, 10) }));
        var bold = await h.ConnectAsAsync(extra: ("max_order_cost", "99999"));
        Assert.Contains("limit of $500", await bold.FailAsync("place_order", new { order = Buy(51, 10) }));
        Assert.Contains(("place", "refused", null), Log(h));
        Assert.Single(Sent(h));
    }

    [Fact]
    public async Task Without_a_limit_any_size_is_allowed_but_undefined_risk_still_is_not()
    {
        await using var h = await StartAsync(settings: ("MAX_ORDER_COST_USD", "none"));
        var c = await h.ConnectAsAsync();
        await c.CallAsync("place_order", new { order = Buy(100_000, 10) });
        Assert.Contains("ALLOW_UNDEFINED_RISK", await c.FailAsync("place_order", new { order = new { legs = new[] { new { symbol = "F", action = "sell_short", quantity = 1 } }, order_type = "market" } }));
    }

    [Fact]
    public async Task Undefined_risk_can_be_allowed_and_still_has_a_size_limit()
    {
        await using var h = await StartAsync(settings: [("ALLOW_UNDEFINED_RISK", "true"), ("MAX_ORDER_COST_USD", "1000")]);
        var c = await h.ConnectAsAsync();
        object Short(int q) => new { order = new { legs = new[] { new { symbol = "F", action = "sell_short", quantity = q } }, order_type = "market" } };
        await c.CallAsync("place_order", Short(100));
        Assert.Contains("limit of $1000", await c.FailAsync("place_order", Short(101)));
    }

    [Fact]
    public async Task Covered_calls_use_the_shares_in_the_account_until_another_order_does()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        object Call(decimal strike) => new { order = new { legs = new[] { new { symbol = Opt('C', strike), action = "sell_to_open", quantity = 1 } }, order_type = "limit", price = 5 } };
        await c.CallAsync("place_order", Call(210));
        Assert.Contains("no limit", await c.FailAsync("place_order", Call(215)));
        // Two at the same moment must not both count on the same shares.
        h.State["alice"].Accounts[0].Orders.Clear();
        var both = await Task.WhenAll(c.TryCallAsync("place_order", Call(210)), c.TryCallAsync("place_order", Call(215)));
        Assert.Single(both, r => r.Ok);
    }

    [Fact]
    public async Task The_same_key_never_places_twice()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => c.CallAsync("place_order", new { order = Buy(), idempotency_key = "k1" })));
        Assert.Single(Sent(h));
        Assert.Single(results.Select(r => (string)r["order_id"]!).Distinct());
        Assert.Equal(7, results.Count(r => r["duplicate"] is not null));
        Assert.Contains("different order", await c.FailAsync("place_order", new { order = Buy(2), idempotency_key = "k1" }));
        Assert.Contains("100 characters", await c.FailAsync("place_order", new { order = Buy(), idempotency_key = new string('x', 101) }));
        // Another user's keys are their own.
        await (await h.ConnectAsAsync("bob")).CallAsync("place_order", new { order = Buy(), idempotency_key = "k1", account = "6789" });
        Assert.Equal(2, Sent(h).Count);
    }

    [Fact]
    public async Task A_lost_answer_is_an_unknown_outcome_and_a_retry_is_not_sent()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        h.State.On("POST " + Orders, (context, _) => { context.Abort(); return Task.FromResult<IResult?>(Results.Empty); });
        var args = new { order = Buy(), idempotency_key = "k" };
        Assert.Contains("outcome is unknown", await c.FailAsync("place_order", args));
        h.State.Overrides.Clear();
        var again = await c.CallAsync("place_order", args);
        Assert.Equal((true, "unknown"), ((bool)again["duplicate"]!, (string)again["status"]!));
        Assert.Single(Sent(h));
        Assert.Equal([("place", "unknown", "k")], Log(h));
    }

    [Fact]
    public async Task A_client_that_hangs_up_does_not_interrupt_the_order()
    {
        await using var h = await StartAsync();
        var tokens = await h.SignInAsync();
        var arrived = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        h.State.On("POST " + Orders, async (_, _) => { arrived.SetResult(); await release.Task; return null; });
        using var cancel = new CancellationTokenSource();
        using var http = h.Browser();
        http.DefaultRequestHeaders.Authorization = new("Bearer", tokens.Access);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "place_order", arguments = new { order = Buy(), idempotency_key = "k" } } });
        var call = http.PostAsync("/mcp", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), cancel.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        release.SetResult();
        for (var i = 0; i < 100 && Log(h) is not [(_, "accepted", _)]; i++) await Task.Delay(50, Ct);
        Assert.Equal([("place", "accepted", "k")], Log(h));
    }

    [Fact]
    public async Task A_rejection_is_final_and_frees_the_key()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        h.State.On("POST " + Orders, 400, """{"message":"Not enough buying power"}""");
        var args = new { order = Buy(), idempotency_key = "k" };
        var text = await c.FailAsync("place_order", args);
        Assert.Contains("Not enough buying power", text);
        Assert.DoesNotContain("unknown", text);
        h.State.Overrides.Clear();
        Assert.Equal("accepted", (string)(await c.CallAsync("place_order", args))["status"]!);
    }

    [Fact]
    public async Task A_failed_lookup_does_not_hide_a_placed_order()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        h.State.On("GET " + Orders + "/*", 404);
        var r = await c.CallAsync("place_order", new { order = Buy() });
        Assert.Equal("accepted", (string)r["status"]!);
        Assert.NotNull(r["order_id"]);
        Assert.Null(r["order"]);
    }

    [Fact]
    public async Task Preview_shows_costs_and_this_servers_verdict_without_placing()
    {
        await using var h = await StartAsync(settings: ("MAX_ORDER_COST_USD", "500"));
        var c = await h.ConnectAsAsync();
        var ok = await c.CallAsync("preview_order", new { order = Buy(10, 10) });
        Assert.Equal((true, 0.65m, 0.02m, 100m), ((bool)ok["allowed_here"]!, (decimal)ok["commission"]!, (decimal)ok["fees"]!, (decimal)ok["worst_case_cost"]!));
        Assert.DoesNotContain("11112345", ok.ToJsonString());
        var big = await c.CallAsync("preview_order", new { order = Buy(100, 10) });
        Assert.Contains("limit of $500", (string)big["refused_because"]!);
        var naked = await c.CallAsync("preview_order", new { order = new { legs = new[] { new { symbol = Opt('P', 200), action = "sell_to_close", quantity = 1 } }, order_type = "market" } });
        Assert.Contains("no such position", (string)naked["refused_because"]!);
        var oco = await c.CallAsync("preview_order", new { order = new { legs = new[] { new { symbol = "AAPL", action = "sell", quantity = 100 } }, order_type = "oco", take_profit = 250, stop_loss = 150 } });
        Assert.Contains("grouped", (string)oco["note"]!);
        h.State.On("POST /trader/v1/accounts/HASHALICE1/previewOrder", 200, """{"orderStrategy":{},"orderValidationResult":{"rejects":[{"activityMessage":"No"}],"warns":[{"message":"Careful"}]}}""");
        var rejected = await c.CallAsync("preview_order", new { order = Buy() });
        Assert.Equal(("No", "Careful"), ((string)rejected["schwab_rejects"]![0]!, (string)rejected["schwab_warnings"]![0]!));
        Assert.Empty(Sent(h));
        Assert.Empty(Log(h));
    }

    [Fact]
    public async Task Replacing_keeps_everything_that_was_not_changed()
    {
        await using var h = await StartAsync(settings: ("MAX_ORDER_COST_USD", "500"));
        var c = await h.ConnectAsAsync();
        var id = (string)(await c.CallAsync("place_order", new { order = new { legs = new[] { new { symbol = "F", action = "buy", quantity = 10 } }, order_type = "limit", price = 9, duration = "good_till_cancel", session = "seamless", cancel_date = DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd") } }))["order_id"]!;
        Assert.Contains("Give a new", await c.FailAsync("replace_order", new { order_id = id }));
        Assert.Contains("limit of $500", await c.FailAsync("replace_order", new { order_id = id, quantity = 100 }));
        Assert.Contains("'stop_price' doesn't apply", await c.FailAsync("replace_order", new { order_id = id, stop_price = 5 }));
        var r = await c.CallAsync("replace_order", new { order_id = id, price = 9.25 });
        Assert.NotEqual(id, (string)r["order_id"]!);
        var body = Sent(h).Single(s => s.Method == "PUT").Body!.AsObject();
        var original = Sent(h).First().Body!.AsObject();
        Assert.Equal("9.25", (string)body["price"]!);
        body["price"] = "9.00";
        Assert.Equal(original.ToJsonString(), body.ToJsonString());
        Assert.Contains("is replaced", await c.FailAsync("replace_order", new { order_id = id, price = 9 }));
    }

    [Fact]
    public async Task Replacing_a_partly_filled_order_covers_the_rest_and_groups_are_refused()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var id = (string)(await c.CallAsync("place_order", new { order = Buy(10, 9) }))["order_id"]!;
        h.State["alice"].Accounts[0].Orders[0]["remainingQuantity"] = 4;
        await c.CallAsync("replace_order", new { order_id = id, price = 8 });
        Assert.Equal(4, (int)Sent(h).Last().Body!["orderLegCollection"]![0]!["quantity"]!);

        id = (string)(await c.CallAsync("place_order", new { order = new { legs = new[] { new { symbol = "F", action = "buy", quantity = 10 } }, order_type = "limit", price = 9, take_profit = 12 } }))["order_id"]!;
        Assert.Contains("Bracket", await c.FailAsync("replace_order", new { order_id = id, price = 8 }));

        id = (string)(await c.CallAsync("place_order", new { order = new { legs = new[] { new { symbol = Opt('C', 200), action = "buy_to_open", quantity = 1 }, new { symbol = Opt('C', 210), action = "sell_to_open", quantity = 1 } }, order_type = "net_debit", price = 3 } }))["order_id"]!;
        Assert.Contains("combination", await c.FailAsync("replace_order", new { order_id = id, quantity = 2 }));
        await c.CallAsync("replace_order", new { order_id = id, price = 3.5 });
        h.State["alice"].Accounts[0].Orders.Last()["orderType"] = "TRAILING_STOP";
        Assert.Contains("trailing_stop order can't", await c.FailAsync("replace_order", new { order_id = (string)h.State["alice"].Accounts[0].Orders.Last()["orderId"]!.ToString(), price = 3 }));
    }

    [Fact]
    public async Task Cancelling()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var id = (string)(await c.CallAsync("place_order", new { order = Buy() }))["order_id"]!;
        Assert.True((bool)(await c.CallAsync("cancel_order", new { order_id = id }))["cancel_requested"]!);
        Assert.Equal("CANCELED", (string)(await c.CallAsync("get_order", new { order_id = id }))["status"]!);
        Assert.Contains("cannot be canceled", await c.FailAsync("cancel_order", new { order_id = id }));
        Assert.Contains("must be a number", await c.FailAsync("cancel_order", new { order_id = "../../orders" }));
        Assert.Equal(["accepted", "accepted", "rejected"], Log(h).Select(l => l.Status));
    }

    [Theory]
    [InlineData("AAPL", "EQUITY", 100, "SELL")]
    [InlineData("TSLA", "EQUITY", -10, "BUY_TO_COVER")]
    [InlineData("C", "OPTION", 2, "SELL_TO_CLOSE")]
    [InlineData("P", "OPTION", -2, "BUY_TO_CLOSE")]
    public async Task Closing_picks_the_right_side_and_size(string symbol, string type, int quantity, string instruction)
    {
        await using var h = await StartAsync();
        if (type == "OPTION") symbol = Opt(symbol[0], 200);
        if (symbol != "AAPL") h.State["alice"].Accounts[0].Hold(symbol, type, quantity, 5, 5, type == "OPTION" ? "AAPL" : null);
        var c = await h.ConnectAsAsync();
        await c.CallAsync("close_position", new { symbol });
        var leg = Sent(h).Single().Body!["orderLegCollection"]![0]!;
        Assert.Equal((instruction, Math.Abs(quantity)), ((string)leg["instruction"]!, (int)leg["quantity"]!));
        Assert.Contains("only has", await c.FailAsync("close_position", new { symbol, quantity = 1000 }));
        Assert.Contains("no position", await c.FailAsync("close_position", new { symbol = "SPY" }));
    }

    [Fact]
    public async Task Closing_part_with_a_limit_can_be_repeated_safely()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var args = new { symbol = "AAPL", quantity = 40, order_type = "limit", price = 210, idempotency_key = "c" };
        await c.CallAsync("close_position", args);
        h.State["alice"].Accounts[0].Positions.Clear(); // sold meanwhile: a repeat must not fail or sell more
        Assert.True((bool)(await c.CallAsync("close_position", args))["duplicate"]!);
        Assert.Equal((40, "210.00"), ((int)Sent(h).Single().Body!["orderLegCollection"]![0]!["quantity"]!, (string)Sent(h).Single().Body!["price"]!));
    }

    [Fact]
    public async Task Rolling_closes_and_opens_in_one_order()
    {
        await using var h = await StartAsync();
        var near = Opt('C', 210);
        h.State["alice"].Accounts[0].Hold(near, "OPTION", -1, 5, 5, "AAPL");
        var c = await h.ConnectAsAsync();
        await c.CallAsync("roll_option_position", new { symbol = near, order_type = "net_credit", price = 1.5, new_expiration = FakeMarket.Expiry(2).ToString("yyyy-MM-dd") });
        var body = Sent(h).Single().Body!;
        Assert.Equal(("NET_CREDIT", "CALENDAR"), ((string)body["orderType"]!, (string)body["complexOrderStrategyType"]!));
        Assert.Equal([("BUY_TO_CLOSE", near), ("SELL_TO_OPEN", Opt('C', 210, 2))], body["orderLegCollection"]!.AsArray().Select(l => ((string)l!["instruction"]!, (string)l["instrument"]!["symbol"]!)));

        Task<string> Fail(object args) => c.FailAsync("roll_option_position", args);
        Assert.Contains("differs", await Fail(new { symbol = near, order_type = "market" }));
        Assert.Contains("not an option", await Fail(new { symbol = "AAPL", order_type = "market", new_strike = 1 }));
        Assert.Contains("above 0", await Fail(new { symbol = near, order_type = "market", new_strike = -1 }));
        Assert.Contains("no position", await Fail(new { symbol = Opt('C', 250), order_type = "market", new_strike = 260 }));
    }

    [Fact]
    public async Task Rolling_a_bought_option()
    {
        await using var h = await StartAsync();
        h.State["alice"].Accounts[0].Hold(Opt('P', 190), "OPTION", 3, 5, 5, "AAPL");
        await (await h.ConnectAsAsync()).CallAsync("roll_option_position", new { symbol = Opt('P', 190), order_type = "net_debit", price = 2, new_strike = 200, quantity = 2 });
        Assert.Equal(["SELL_TO_CLOSE", "BUY_TO_OPEN"], Sent(h).Single().Body!["orderLegCollection"]!.AsArray().Select(l => (string)l!["instruction"]!));
        Assert.Equal(2, (int)Sent(h).Single().Body!["quantity"]!);
    }

    [Fact]
    public async Task Orders_are_listed_by_status()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync("bob");
        var working = (string)(await c.CallAsync("place_order", new { order = Buy(), account = "6789" }))["order_id"]!;
        await c.CallAsync("place_order", new { order = new { legs = new[] { new { symbol = "F", action = "buy", quantity = 1 } }, order_type = "market" }, account = "9999" });
        Assert.Equal(2, (int)(await c.CallAsync("list_orders"))["total"]!);
        Assert.Equal(1, (int)(await c.CallAsync("list_orders", new { account = "9999" }))["total"]!);
        Assert.Equal(working, (string)(await c.CallAsync("list_orders", new { status = "open" }))["orders"]![0]!["order_id"]!);
        Assert.Equal(1, (int)(await c.CallAsync("list_orders", new { status = "filled", limit = 1 }))["total"]!);
        Assert.Contains("one year", await c.FailAsync("list_orders", new { from = "2020-01-01" }));
        Assert.Contains("before", await c.FailAsync("list_orders", new { from = "2026-02-01", to = "2026-01-01" }));
        Assert.Contains("status", await c.FailAsync("list_orders", new { status = "lost" }));
        // The exits of a filled bracket are still open.
        h.State["bob"].Accounts[0].Orders.Clear();
        h.State["bob"].Accounts[1].Orders.Single()["childOrderStrategies"] = new JsonArray(new JsonObject { ["orderStrategyType"] = "OCO", ["childOrderStrategies"] = new JsonArray(new JsonObject { ["status"] = "WORKING" }) });
        Assert.Equal(1, (int)(await c.CallAsync("list_orders", new { status = "open" }))["total"]!);
        // Never someone else's.
        Assert.Contains("Order not found", await (await h.ConnectAsAsync("alice")).FailAsync("get_order", new { order_id = working }));
    }

    [Fact]
    public async Task Fills_are_averaged()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var id = (string)(await c.CallAsync("place_order", new { order = Buy() }))["order_id"]!;
        h.State["alice"].Accounts[0].Orders[0]["orderActivityCollection"] = JsonNode.Parse("""[{"executionLegs":[{"price":10,"quantity":1}]},{"executionLegs":[{"price":13,"quantity":2}]}]""");
        Assert.Equal(12m, (decimal)(await c.CallAsync("get_order", new { order_id = id }))["average_fill_price"]!);
    }
}
