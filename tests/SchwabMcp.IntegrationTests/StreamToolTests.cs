using System.Text.Json.Nodes;
using SchwabMcp.Server.Streaming;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class StreamToolTests
{
    private static JsonObject Json(string s) => JsonNode.Parse(s)!.AsObject();
    private static JsonObject BookOf(decimal bid) => Json($$"""{"1":1767000000000,"2":[{"0":{{bid - 1}},"1":300,"2":2},{"0":{{bid}},"1":100,"2":1}],"3":[{"0":{{bid + 2}},"1":50,"2":1},{"0":{{bid + 1}},"1":70,"2":1}]}""");
    private static JsonObject News(string id, string title, long time = 1767000000000, string? symbols = null) => new() { ["1"] = time, ["2"] = id, ["4"] = title, ["7"] = symbols, ["8"] = "false", ["9"] = "Wire" };
    private static JsonObject Bar(long time, decimal close) => new() { ["1"] = time, ["2"] = close, ["3"] = close + 1, ["4"] = close - 1, ["5"] = close, ["6"] = 10 };
    private static JsonObject Fill(string account, int order) => new() { ["1"] = account, ["2"] = "OrderFillCompleted", ["3"] = $$"""{"SchwabOrderID":"{{order}}","AccountNumber":"{{account}}"}""" };

    [Fact]
    public async Task Market_depth_is_sorted_and_picks_the_venue()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var s = h.Fake.Streamer;
        s.Snapshots[("NASDAQ_BOOK", "AAPL")] = BookOf(199);
        s.Snapshots[("NYSE_BOOK", "AAPL")] = BookOf(150);
        s.Snapshots[("OPTIONS_BOOK", "AAPL  270115C00200000")] = BookOf(5);

        var r = await c.CallAsync("get_market_depth", new { symbol = "aapl", venue = "nasdaq" });
        Assert.Equal([199m, 198m], r["bids"]!.AsArray().Select(b => (decimal)b!["price"]!));
        Assert.Equal([200m, 201m], r["asks"]!.AsArray().Select(b => (decimal)b!["price"]!));
        Assert.Equal((100m, 1), ((decimal)r["bids"]![0]!["size"]!, (int)r["bids"]![0]!["orders"]!));
        Assert.Single((await c.CallAsync("get_market_depth", new { symbol = "AAPL", venue = "nasdaq", levels = 1 }))["bids"]!.AsArray());
        Assert.Equal("OPTIONS", (string)(await c.CallAsync("get_market_depth", new { symbol = ".AAPL270115C200" }))["venue"]!);

        h.State.On("GET /marketdata/v1/quotes", 200, """{"AAPL":{"symbol":"AAPL","assetMainType":"EQUITY","quote":{"lastPrice":150},"reference":{"exchangeName":"NYSE"}}}""");
        Assert.Equal("NYSE", (string)(await c.CallAsync("get_market_depth", new { symbol = "AAPL" }))["venue"]!);
        Assert.Equal(1, s.TotalLogins); // everything went over one connection
    }

    [Fact]
    public async Task Silence_is_explained()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        Assert.Contains("closed", (string)(await c.CallAsync("get_market_depth", new { symbol = "F", venue = "nyse", wait_seconds = 1 }))["note"]!);
        Assert.Contains("No headlines", (string)(await c.CallAsync("get_news_headlines", new { symbols = new[] { "F" }, wait_seconds = 1 }))["note"]!);
        Assert.Contains("No candle", (string)(await c.CallAsync("get_futures_chart", new { symbol = "/ES", wait_seconds = 1 }))["note"]!);
        Assert.Empty((await c.CallAsync("get_account_activity", new { wait_seconds = 1 }))["events"]!.AsArray());
    }

    [Theory]
    [InlineData("get_market_depth", """{"symbol":"F","levels":0}""", "levels")]
    [InlineData("get_market_depth", """{"symbol":"F","venue":"mars"}""", "venue")]
    [InlineData("get_market_depth", """{"symbol":"F","wait_seconds":60}""", "wait_seconds")]
    [InlineData("get_news_headlines", """{"symbols":[]}""", "symbol")]
    [InlineData("get_news_headlines", """{"symbols":["F"],"limit":500}""", "limit")]
    [InlineData("get_futures_chart", """{"symbol":"F"}""", "slash")]
    [InlineData("get_account_activity", """{"since":"soon"}""", "since")]
    public async Task Bad_input_never_opens_a_stream(string tool, string args, string expected)
    {
        await using var h = await StartAsync();
        Assert.Contains(expected, await (await h.ConnectAsAsync()).FailAsync(tool, JsonNode.Parse(args)));
        Assert.Equal(0, h.Fake.Streamer.TotalLogins);
    }

    [Fact]
    public async Task Headlines_are_merged_sorted_and_not_repeated()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        h.Fake.Streamer.Snapshots[("NEWS_HEADLINE", "AAPL")] = News("1", "Older");
        h.Fake.Streamer.Snapshots[("NEWS_HEADLINE", "MSFT")] = News("2", "Newer", 1767000900000, "MSFT,TSLA");
        await c.CallAsync("get_news_headlines", new { symbols = new[] { "AAPL" } });
        var r = await c.CallAsync("get_news_headlines", new { symbols = new[] { "AAPL", "MSFT" } }); // sends AAPL's headline again
        Assert.Equal(["Newer", "Older"], r["headlines"]!.AsArray().Select(x => (string)x!["title"]!));
        Assert.Equal(["MSFT", "TSLA"], r["headlines"]![0]!["symbols"]!.AsArray().Select(x => (string)x!));
        Assert.Equal("Older", (string)Assert.Single((await c.CallAsync("get_news_headlines", new { symbols = new[] { "AAPL" } }))["headlines"]!.AsArray())!["title"]!);
    }

    [Fact]
    public async Task Futures_candles_build_up_and_the_last_one_is_replaced()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        h.Fake.Streamer.Snapshots[("CHART_FUTURES", "/ES")] = Bar(1767000000000, 6000);
        Assert.Equal(1, (int)(await c.CallAsync("get_futures_chart", new { symbol = "/es" }))["count"]!);
        await h.Fake.Streamer.PushAsync("alice", "CHART_FUTURES", "/ES", Bar(1767000060000, 6001));
        await h.Fake.Streamer.PushAsync("alice", "CHART_FUTURES", "/ES", Bar(1767000060000, 6002));
        var stream = h.Service<StreamHub>().For(h.IdOf("alice"));
        await EventuallyAsync(() => stream.Chart("/ES") is [_, { Close: 6002 }], "the second candle");
        var candles = (await c.CallAsync("get_futures_chart", new { symbol = "/ES", bars = 1 }))["candles"]!.AsArray();
        Assert.Equal(6002m, (decimal)Assert.Single(candles)![4]!);
    }

    [Fact]
    public async Task Account_activity_hides_account_numbers_and_can_be_filtered()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        Assert.Empty((await c.CallAsync("get_account_activity", new { wait_seconds = 1 }))["events"]!.AsArray());
        var key = h.Fake.Streamer.Requests.Single(r => r.Service == "ACCT_ACTIVITY").Keys;
        var waiting = c.TryCallAsync("get_account_activity", new { wait_seconds = 20 });
        await h.Fake.Streamer.PushAsync("alice", "ACCT_ACTIVITY", key, new() { ["1"] = "", ["2"] = "SUBSCRIBED", ["3"] = "" });
        await h.Fake.Streamer.PushAsync("alice", "ACCT_ACTIVITY", key, Fill("11112345", 77));
        var (ok, text) = await waiting;
        Assert.True(ok, text);
        var e = Assert.Single(JsonNode.Parse(text)!["events"]!.AsArray())!;
        Assert.Equal(("OrderFillCompleted", "77"), ((string)e["type"]!, (string)e["data"]!["SchwabOrderID"]!));
        Assert.DoesNotContain("11112345", text);
        Assert.DoesNotContain("11112345", h.Logs.All);
        Assert.Empty((await c.CallAsync("get_account_activity", new { since = (string)e["received"]!, wait_seconds = 1 }))["events"]!.AsArray());
    }

    [Fact]
    public async Task Users_have_separate_streams()
    {
        await using var h = await StartAsync();
        var (alice, bob) = (await h.ConnectAsAsync("alice"), await h.ConnectAsAsync("bob"));
        foreach (var c in new[] { alice, bob }) await c.CallAsync("get_account_activity", new { wait_seconds = 1 });
        Assert.Equal(2, h.Fake.Streamer.Connections);
        foreach (var key in h.Fake.Streamer.Requests.Where(r => r.Service == "ACCT_ACTIVITY").Select(r => r.Keys).ToList())
            await h.Fake.Streamer.PushAsync("alice", "ACCT_ACTIVITY", key, Fill("11112345", 1));
        Assert.NotEmpty((await alice.CallAsync("get_account_activity", new { wait_seconds = 5 }))["events"]!.AsArray());
        Assert.Empty((await bob.CallAsync("get_account_activity", new { wait_seconds = 1 }))["events"]!.AsArray());

        await alice.CallAsync("disconnect");
        await EventuallyAsync(() => h.Fake.Streamer.Connections == 1, "alice's stream closing");
        Assert.True(h.Service<StreamHub>().For(h.IdOf("bob")).Connected);
    }

    [Fact]
    public async Task A_dropped_connection_comes_back_with_its_subscriptions()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var s = h.Fake.Streamer;
        s.Snapshots[("NASDAQ_BOOK", "AAPL")] = BookOf(199);
        await c.CallAsync("get_market_depth", new { symbol = "AAPL", venue = "nasdaq" });
        await c.CallAsync("get_news_headlines", new { symbols = new[] { "AAPL" }, wait_seconds = 1 });
        await c.CallAsync("get_account_activity", new { wait_seconds = 1 });
        s.RejectedServices["NASDAQ_BOOK"] = 11; // one service failing must not stop the rest
        await s.DropAllAsync();
        await EventuallyAsync(() => s.Requests.Count(r => r.Service == "ACCT_ACTIVITY") == 2 && s.TotalLogins == 2, "the reconnect");
        var stream = h.Service<StreamHub>().For(h.IdOf("alice"));
        Assert.Null(stream.BookOf("AAPL")); // an old order book would be misleading
        await s.PushAsync("alice", "ACCT_ACTIVITY", s.Requests.Last(r => r.Service == "ACCT_ACTIVITY").Keys, Fill("11112345", 5));
        var r = await c.CallAsync("get_account_activity", new { wait_seconds = 5 });
        Assert.Single(r["events"]!.AsArray());
        Assert.Contains("may be missing", (string)r["note"]!);

        Assert.Contains("isn't available", await c.FailAsync("get_market_depth", new { symbol = "AAPL", venue = "nasdaq" }));
        s.RejectedServices.Clear();
        Assert.NotEmpty((await c.CallAsync("get_market_depth", new { symbol = "AAPL", venue = "nasdaq" }))["bids"]!.AsArray());
    }

    [Fact]
    public async Task Failed_reconnects_do_not_multiply()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        await c.CallAsync("get_account_activity", new { wait_seconds = 1 });
        h.Fake.Streamer.RefuseLogins = true;
        await h.Fake.Streamer.DropAllAsync();
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);
        // After 0.25, 1 and 3.25 seconds. The first one is from before the drop.
        Assert.InRange(h.Fake.Streamer.Requests.Count(r => r.Command == "LOGIN"), 2, 4);
        h.Fake.Streamer.RefuseLogins = false;
        await c.CallAsync("get_account_activity", new { wait_seconds = 1 });
        Assert.Equal(1, h.Fake.Streamer.Connections);
    }

    [Fact]
    public async Task Odd_messages_are_skipped()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        await c.CallAsync("get_market_depth", new { symbol = "AAPL", venue = "nasdaq", wait_seconds = 1 });
        foreach (var odd in new[] { "", "{", "[]", "null", "5", """{"notify":[{"heartbeat":"1"}]}""", """{"data":5}""", """{"data":[{"service":"NASDAQ_BOOK","content":[{"key":"AAPL","2":"x"},7]}]}""", """{"data":[{"service":"CHART_FUTURES","content":[{"key":"/ES"}]}]}""", """{"response":[{"requestid":"999"}]}""" })
            await h.Fake.Streamer.SendRawAsync(odd);
        await h.Fake.Streamer.PushAsync("alice", "NASDAQ_BOOK", "AAPL", BookOf(10));
        var stream = h.Service<StreamHub>().For(h.IdOf("alice"));
        await EventuallyAsync(() => stream.BookOf("AAPL")?.Bids is [{ Price: 10 }, ..], "the next good message");
        Assert.Equal(1, h.Fake.Streamer.TotalLogins);
    }

    [Fact]
    public async Task An_unused_stream_is_closed_and_opens_again_on_demand()
    {
        await using var h = await StartAsync(fakeClock: true);
        var c = await h.ConnectAsAsync();
        await c.CallAsync("get_market_depth", new { symbol = "AAPL", venue = "nasdaq", wait_seconds = 1 });
        h.Clock!.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(100, Ct);
        Assert.Equal(1, h.Fake.Streamer.Connections);
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        await EventuallyAsync(() => h.Service<StreamHub>().Open == 0 && h.Fake.Streamer.Connections == 0, "the idle stream closing");
        h.Fake.Streamer.Snapshots[("NASDAQ_BOOK", "AAPL")] = BookOf(199);
        Assert.NotEmpty((await c.CallAsync("get_market_depth", new { symbol = "AAPL", venue = "nasdaq" }))["bids"]!.AsArray());
    }

    [Fact]
    public async Task Calls_at_the_same_time_share_one_connection()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        foreach (var s in new[] { "AAPL", "MSFT", "F", "TSLA" }) h.Fake.Streamer.Snapshots[("NASDAQ_BOOK", s)] = BookOf(50);
        var all = await Task.WhenAll(new[] { "AAPL", "MSFT", "F", "TSLA" }.Select(s => c.CallAsync("get_market_depth", new { symbol = s, venue = "nasdaq" })));
        Assert.All(all, r => Assert.NotEmpty(r["bids"]!.AsArray()));
        Assert.Equal(1, h.Fake.Streamer.TotalLogins);
    }

    [Theory] // The access token goes over this connection, so it has to be encrypted.
    [InlineData("ws://streamer.example.com/ws", "encrypted")]
    [InlineData("http://127.0.0.1/ws", "encrypted")]
    [InlineData("not a url", "no streaming details")]
    [InlineData("ws://127.0.0.1:1/ws", "Could not connect")]
    public async Task Unusable_streaming_addresses_are_refused(string url, string expected)
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        h.State.On("GET /trader/v1/userPreference", 200, $$"""{"streamerInfo":[{"streamerSocketUrl":"{{url}}","schwabClientCustomerId":"CUST-ALICE"}]}""");
        Assert.Contains(expected, await c.FailAsync("get_market_depth", new { symbol = "F", venue = "nyse" }));
    }

    [Fact]
    public async Task A_refused_streaming_login_is_reported()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        h.State.AccessTokens.Clear();
        h.State.On("GET /trader/v1/userPreference", 200, $$"""{"streamerInfo":[{"streamerSocketUrl":"{{h.Fake.Url.Replace("http", "ws")}}/ws","schwabClientCustomerId":"X"}]}""");
        Assert.Contains("refused the login", await c.FailAsync("get_market_depth", new { symbol = "F", venue = "nyse" }));
    }
}
