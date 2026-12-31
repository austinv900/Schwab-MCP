using System.Text.Json.Nodes;
using SchwabMcp.FakeSchwab;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class MarketToolTests
{
    private static string Near(char type, decimal strike) => FakeMarket.OptionSymbol("AAPL", FakeMarket.Expiry(1), type, strike);
    private static string Day(int index) => FakeMarket.Expiry(index).ToString("yyyy-MM-dd");

    [Fact]
    public async Task Quotes_report_unknown_symbols_and_accept_thinkorswim_option_symbols()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var short_ = $".AAPL{FakeMarket.Expiry(1):yyMMdd}C200";
        var r = await c.CallAsync("get_quotes", new { symbols = new[] { "aapl", "NOPE", "/es", short_ } });
        Assert.Equal(["AAPL", "/ES", Near('C', 200)], r["quotes"]!.AsArray().Select(q => (string)q!["symbol"]!));
        Assert.Equal("NOPE", (string)r["not_found"]![0]!);
        Assert.Equal((200m, 2.0408m), ((decimal)r["quotes"]![0]!["last"]!, (decimal)r["quotes"]![0]!["percent_change"]!));
        Assert.Equal(30m, (decimal)r["quotes"]![2]!["implied_volatility"]!);
        var all = await c.CallAsync("get_quotes", new { symbols = new[] { "AAPL" }, all_fields = true });
        Assert.NotNull(all["quotes"]![0]!["reference"]!["exchangeName"]);
        Assert.Contains("at most 100", await c.FailAsync("get_quotes", new { symbols = Enumerable.Range(0, 101).Select(i => "S" + i) }));
    }

    [Fact]
    public async Task Price_history_sends_a_complete_request_and_returns_the_newest_candles()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("get_price_history", new { symbol = "AAPL", bars = 50 });
        Assert.Equal(50, (int)r["count"]!);
        Assert.Matches(@"^\d{4}-\d\d-\d\d$", (string)r["candles"]![0]![0]!);
        Assert.Equal(200m, (decimal)r["candles"]![49]![4]!);
        Assert.Contains("periodType=year&period=20&frequencyType=daily&frequency=1&startDate=", h.State.CallsTo("GET", "pricehistory").Last().Query);

        r = await c.CallAsync("get_price_history", new { symbol = "AAPL", interval = "1h", bars = 5, extended_hours = true });
        Assert.Contains("frequencyType=minute&frequency=30", h.State.CallsTo("GET", "pricehistory").Last().Query);
        Assert.Contains("needExtendedHoursData=true", h.State.CallsTo("GET", "pricehistory").Last().Query);
        Assert.Matches(@"T\d\d:\d\d-0[45]:00$", (string)r["candles"]![0]![0]!);

        Assert.Contains("no candles", (string)(await c.CallAsync("get_price_history", new { symbol = "NOPE" }))["note"]!);
    }

    [Theory]
    [InlineData("""{"symbol":"/ES"}""", "get_futures_chart")]
    [InlineData("""{"symbol":".AAPL270115C200"}""", "options")]
    [InlineData("""{"symbol":"AAPL","interval":"7m"}""", "not a valid interval")]
    [InlineData("""{"symbol":"AAPL","bars":2001}""", "from 1 to 2000")]
    [InlineData("""{"symbol":"AAPL","from":"2026-02-01","to":"2026-01-01"}""", "before")]
    public async Task Bad_history_requests_are_explained(string args, string message)
    {
        await using var h = await StartAsync();
        Assert.Contains(message, await (await h.ConnectAsAsync()).FailAsync("get_price_history", JsonNode.Parse(args)));
        Assert.Empty(h.State.CallsTo("GET", "pricehistory"));
    }

    [Fact]
    public async Task Movers_are_sorted_here()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        async Task<string> First(string sort) => (string)(await c.CallAsync("get_movers", new { sort }))["movers"]![0]!["symbol"]!;
        Assert.Equal(("F", "TSLA", "TSLA", "F"), (await First("volume"), await First("trades"), await First("up"), await First("down")));
        Assert.Equal(8.7m, (decimal)(await c.CallAsync("get_movers", new { sort = "up", index = "nyse" }))["movers"]![0]!["percent_change"]!);
        Assert.EndsWith("/movers/NYSE", h.State.CallsTo("GET", "/movers/").Last().Path);
        Assert.Contains("not a valid index", await c.FailAsync("get_movers", new { index = "../quotes" }));
        h.State.On("GET /marketdata/v1/movers/*", 200, """{"screeners":[]}""");
        Assert.Contains("market hours", (string)(await c.CallAsync("get_movers"))["note"]!);
    }

    [Fact]
    public async Task Market_hours_read_products_under_any_name()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("get_market_hours", new { markets = new[] { "Equity", "option" } });
        Assert.All(r["markets"]!.AsArray(), m => Assert.True((bool)m!["open_that_day"]!));
        Assert.NotNull(r["markets"]![0]!["sessions"]!["regularMarket"]);
        Assert.Equal(4, (await c.CallAsync("get_market_hours"))["markets"]!.AsArray().Count);
        Assert.Contains("week ago", await c.FailAsync("get_market_hours", new { date = "2020-01-01" }));
        Assert.Contains("not a valid market", await c.FailAsync("get_market_hours", new { markets = new[] { "forex" } }));
    }

    [Fact]
    public async Task Instruments_can_be_searched_and_an_empty_answer_is_not_an_error()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        Assert.Equal("AAPL", (string)(await c.CallAsync("search_instruments", new { query = "AAP" }))["instruments"]![0]!["symbol"]!);
        Assert.Equal(2, (int)(await c.CallAsync("search_instruments", new { query = "aapl,tsla", search_by = "symbol" }))["total"]!);
        Assert.Equal(0, (int)(await c.CallAsync("search_instruments", new { query = "ZZZZ" }))["total"]!);
        Assert.Contains("4 characters", await c.FailAsync("search_instruments", new { query = "A.*", search_by = "symbol_regex" }));
        Assert.Contains("'query'", await c.FailAsync("search_instruments", new { query = " " }));
    }

    [Fact]
    public async Task Fundamentals_list_what_was_not_found()
    {
        await using var h = await StartAsync();
        var r = await (await h.ConnectAsAsync()).CallAsync("get_fundamentals", new { symbols = new[] { "AAPL", "NOPE" } });
        Assert.Equal((30m, "NOPE"), ((decimal)r["companies"]![0]!["fundamentals"]!["peRatio"]!, (string)r["not_found"]![0]!));
    }

    [Fact]
    public async Task Expirations()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("get_option_expirations", new { symbol = "AAPL" });
        Assert.Equal((4, Day(0), true), (r["expirations"]!.AsArray().Count, (string)r["expirations"]![0]!["date"]!, (bool)r["expirations"]![1]!["monthly"]!));
        Assert.Contains("no options", await c.FailAsync("get_option_expirations", new { symbol = "NOPE" }));
    }

    [Fact]
    public async Task Chains_are_bounded_and_drop_missing_values()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        // Schwab fails on SPY's whole chain.
        var spy = await c.CallAsync("get_option_chain", new { symbol = "SPY", strikes = 4 });
        Assert.Equal((3, 4), (spy["expirations"]!.AsArray().Count, spy["expirations"]![0]!["strikes"]!.AsArray().Count));

        var one = await c.CallAsync("get_option_chain", new { symbol = "AAPL", expiration = Day(1), strike = 205, contract_type = "call" });
        var strike = Assert.Single(Assert.Single(one["expirations"]!.AsArray())!["strikes"]!.AsArray())!;
        Assert.Equal((205m, Near('C', 205)), ((decimal)strike["strike"]!, (string)strike["call"]!["symbol"]!));
        Assert.Null(strike["put"]);
        Assert.DoesNotContain("strikeCount", h.State.CallsTo("GET", "/chains").Last().Query);

        var wide = await c.CallAsync("get_option_chain", new { symbol = "AAPL", strikes = 100, range = "otm" });
        Assert.DoesNotContain("-999", wide.ToJsonString());
        Assert.Contains("range=OTM", h.State.CallsTo("GET", "/chains").Last().Query);
    }

    [Theory]
    [InlineData("""{"symbol":"AAPL","from":"2020-01-01"}""", "Expired")]
    [InlineData("""{"symbol":"AAPL","from":"2099-02-01","to":"2099-01-01"}""", "before")]
    [InlineData("""{"symbol":"AAPL","strikes":0}""", "from 1 to 100")]
    [InlineData("""{"symbol":"AAPL","strike":-1}""", "above 0")]
    [InlineData("""{"symbol":"AAPL","contract_type":"both"}""", "contract_type")]
    [InlineData("""{"symbol":"NOPE"}""", "no options")]
    public async Task Bad_chain_requests_are_explained(string args, string message)
    {
        await using var h = await StartAsync();
        Assert.Contains(message, await (await h.ConnectAsAsync()).FailAsync("get_option_chain", JsonNode.Parse(args)));
    }

    [Fact]
    public async Task Theoretical_prices_and_implied_volatility()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("calculate_theoretical_price", new { type = "call", underlying_price = 100, strike = 100, days = 365, volatility = 20, interest_rate = 5, style = "european", market_price = 10.4506 });
        Assert.Equal((10.4506, 20.0), ((double)r["theoretical_price"]!, (double)r["implied_volatility"]!));
        r = await c.CallAsync("calculate_theoretical_price", new { type = "put", underlying_price = 100, strike = 120, days = 30, market_price = 10 });
        Assert.Contains("No volatility", (string)r["note"]!);
        r = await c.CallAsync("calculate_theoretical_price", new { type = "put", underlying_price = 100, strike = 100, expiration = Day(1), market_price = 3 });
        Assert.Equal(3.0, (double)r["theoretical_price"]!, 2);
    }

    [Theory]
    [InlineData("""{"type":"call","underlying_price":100,"strike":100,"volatility":20}""", "'expiration' or 'days'")]
    [InlineData("""{"type":"call","underlying_price":100,"strike":100,"days":30}""", "'volatility', 'market_price'")]
    [InlineData("""{"type":"call","underlying_price":0,"strike":100,"days":30,"volatility":20}""", "above 0")]
    [InlineData("""{"type":"call","underlying_price":100,"strike":100,"days":30,"volatility":0}""", "'volatility'")]
    [InlineData("""{"type":"call","underlying_price":100,"strike":100,"days":-1,"volatility":20}""", "10 years")]
    [InlineData("""{"type":"call","underlying_price":100,"strike":100,"days":30,"volatility":20,"interest_rate":99}""", "Rates")]
    [InlineData("""{"type":"swap","underlying_price":100,"strike":100,"days":30,"volatility":20}""", "not a valid type")]
    public async Task Bad_pricing_inputs_are_explained(string args, string message)
    {
        await using var h = await StartAsync();
        Assert.Contains(message, await (await h.ConnectAsAsync()).FailAsync("calculate_theoretical_price", JsonNode.Parse(args)));
    }

    [Fact]
    public async Task A_vertical_spread_is_analysed_exactly()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("analyze_option_strategy", new
        {
            legs = new[] { new { symbol = Near('C', 200), quantity = 1, price = 7 }, new { symbol = Near('C', 210), quantity = -1, price = 3 } }, prices = new[] { 190, 204, 220 },
        });
        Assert.Equal((400m, 600m, 400m, 204m), ((decimal)r["net_cost"]!, (decimal)r["at_expiration"]!["max_profit"]!, (decimal)r["at_expiration"]!["max_loss"]!, (decimal)r["at_expiration"]!["break_evens"]![0]!));
        Assert.Equal([-400.0, 0.0, 600.0], r["profit_and_loss"]!.AsArray().Select(p => (double)p!["at_first_expiration"]!));
        Assert.InRange((double)r["chance_of_profit_percent"]!, 25, 50);
        Assert.InRange((decimal)r["greeks"]!["delta"]!, 1, 50);
    }

    [Fact]
    public async Task Covered_calls_calendars_and_naked_calls()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        async Task<JsonNode> Analyze(params object[] legs) => await c.CallAsync("analyze_option_strategy", new { legs });
        var covered = await Analyze(new { symbol = "AAPL", quantity = 100, price = 200 }, new { symbol = Near('C', 210), quantity = -1, price = 3 });
        Assert.Equal(1300m, (decimal)covered["at_expiration"]!["max_profit"]!);
        var naked = await Analyze(new { symbol = Near('C', 210), quantity = -1 });
        Assert.Equal(("unlimited", "unlimited"), ((string)naked["at_expiration"]!["max_loss"]!, (string)naked["worst_case_loss"]!));
        var later = FakeMarket.OptionSymbol("AAPL", FakeMarket.Expiry(2), 'C', 200);
        var calendar = await Analyze(new { symbol = Near('C', 200), quantity = -1, price = 5 }, new { symbol = later, quantity = 1, price = 8 });
        Assert.Null(calendar["at_expiration"]);
        Assert.Equal(300m, (decimal)calendar["worst_case_loss"]!);
    }

    [Fact]
    public async Task Bad_strategies_are_explained()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        Task<string> Fail(object args) => c.FailAsync("analyze_option_strategy", args);
        var leg = new { symbol = Near('C', 200), quantity = 1 };
        Assert.Contains("1 to 8", await Fail(new { legs = Array.Empty<object>() }));
        Assert.Contains("can't be 0", await Fail(new { legs = new[] { new { symbol = "AAPL", quantity = 0 } } }));
        Assert.Contains("at least one option", await Fail(new { legs = new[] { new { symbol = "AAPL", quantity = 1 } } }));
        Assert.Contains("same underlying", await Fail(new { legs = new object[] { leg, new { symbol = "MSFT", quantity = 1 } } }));
        Assert.Contains("no quote", await Fail(new { legs = new[] { new { symbol = "NOPE", quantity = 1 } } }));
        Assert.Contains("first expiration", await Fail(new { legs = new[] { leg }, date = Day(3) }));
        Assert.Contains("above 0", await Fail(new { legs = new[] { leg }, prices = new[] { 0 } }));
    }
}
