using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class ListToolTests
{
    [Fact]
    public async Task Watchlists_can_be_made_changed_and_deleted()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        await c.CallAsync("save_watchlist", new { name = "Tech", symbols = new[] { "aapl", "MSFT", "NOPE" } });
        Assert.Equal(4, (int)(await c.CallAsync("save_watchlist", new { name = "tech", symbols = new[] { "TSLA", "AAPL" }, mode = "add" }))["count"]!);
        Assert.Equal(3, (int)(await c.CallAsync("save_watchlist", new { name = "TECH", symbols = new[] { "MSFT" }, mode = "remove" }))["count"]!);
        var w = await c.CallAsync("get_watchlist", new { name = "Tech" });
        Assert.Equal((200m, "No quote found."), ((decimal)w["symbols"]![0]!["last"]!, (string)w["symbols"]![1]!["description"]!));
        Assert.Single((await c.CallAsync("list_watchlists"))["watchlists"]!.AsArray());
        await c.CallAsync("save_watchlist", new { name = "tech", symbols = new[] { "AAPL", "NOPE", "TSLA" }, mode = "remove" });
        Assert.Empty((await c.CallAsync("get_watchlist", new { name = "Tech" }))["symbols"]!.AsArray());
        await c.CallAsync("delete_watchlist", new { name = "tech" });
        Assert.Contains("no watchlist", await c.FailAsync("delete_watchlist", new { name = "tech" }));
        Assert.Contains("no watchlist", await c.FailAsync("get_watchlist", new { name = "tech" }));
        Assert.Contains("60 characters", await c.FailAsync("save_watchlist", new { name = " ", symbols = new[] { "A" } }));
    }

    [Fact]
    public async Task Lists_belong_to_one_user_and_survive_signing_out()
    {
        await using var h = await StartAsync();
        var (alice, bob) = (await h.ConnectAsAsync("alice"), await h.ConnectAsAsync("bob"));
        var scan = new { conditions = new[] { "price > 1" }, symbols = new[] { "F" } };
        foreach (var c in new[] { alice, bob })
        {
            await c.CallAsync("save_watchlist", new { name = "Mine", symbols = new[] { c == alice ? "AAPL" : "TSLA" } });
            await c.CallAsync("save_scan", new { name = "Mine", scan });
        }
        await bob.CallAsync("delete_scan", new { name = "Mine" });
        await bob.CallAsync("delete_watchlist", new { name = "Mine" });
        Assert.Equal("AAPL", (string)(await alice.CallAsync("list_watchlists"))["watchlists"]![0]!["symbols"]![0]!);
        Assert.Single((await alice.CallAsync("list_scans"))["scans"]!.AsArray());

        await alice.CallAsync("disconnect");
        alice = await h.ConnectAsAsync();
        Assert.Single((await alice.CallAsync("list_watchlists"))["watchlists"]!.AsArray());
        await alice.CallAsync("disconnect", new { delete_my_data = true });
        Assert.Empty((await (await h.ConnectAsAsync()).CallAsync("list_watchlists"))["watchlists"]!.AsArray());
    }

    [Fact]
    public async Task The_number_of_lists_is_limited()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        for (var i = 0; i < 100; i++) await c.CallAsync("save_watchlist", new { name = "L" + i, symbols = new[] { "F" } });
        Assert.Contains("already have 100", await c.FailAsync("save_watchlist", new { name = "one more", symbols = new[] { "F" } }));
        await c.CallAsync("save_watchlist", new { name = "L5", symbols = new[] { "AAPL" } });
    }

    [Fact]
    public async Task Scans_filter_sort_and_only_load_what_they_need()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var all = new[] { "AAPL", "MSFT", "TSLA", "F", "NOPE" };
        var r = await c.CallAsync("run_scan", new { scan = new { conditions = new[] { "price > 100" }, symbols = all, sort_by = "price", descending = false } });
        Assert.Equal(["AAPL", "TSLA", "MSFT"], r["matches"]!.AsArray().Select(m => (string)m!["symbol"]!));
        Assert.Equal((5, "NOPE"), ((int)r["scanned"]!, (string)r["skipped_missing_data"]![0]!));
        Assert.Empty(h.State.CallsTo("GET", "pricehistory"));
        Assert.Empty(h.State.CallsTo("GET", "instruments"));

        r = await c.CallAsync("run_scan", new { scan = new { conditions = new[] { "pe_ratio < 10", "rsi(14) >= 0" }, symbols = all } });
        Assert.Equal("F", (string)Assert.Single(r["matches"]!.AsArray())!["symbol"]!);
        Assert.Equal(["pe_ratio", "rsi(14)"], r["matches"]![0]!["values"]!.AsObject().Select(v => v.Key));
        Assert.Single(h.State.CallsTo("GET", "pricehistory")); // only for the symbol that was left
    }

    [Fact]
    public async Task Saved_scans_watchlists_and_movers()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        await c.CallAsync("save_watchlist", new { name = "W", symbols = new[] { "AAPL", "F" } });
        await c.CallAsync("save_scan", new { name = "Cheap", scan = new { conditions = new[] { "price < 50" }, watchlist = "w" } });
        Assert.Equal("F", (string)(await c.CallAsync("run_scan", new { name = "cheap" }))["matches"]![0]!["symbol"]!);
        Assert.Equal(3, (int)(await c.CallAsync("run_scan", new { scan = new { conditions = new[] { "price > 0" }, movers_index = "$SPX", limit = 1 } }))["matched"]!);
        await c.CallAsync("delete_scan", new { name = "Cheap" });
        Assert.Contains("no scan", await c.FailAsync("run_scan", new { name = "Cheap" }));
        Assert.Contains("no scan", await c.FailAsync("delete_scan", new { name = "Cheap" }));
    }

    [Fact]
    public async Task Too_many_histories_are_reported()
    {
        await using var h = await StartAsync();
        var symbols = Enumerable.Range(0, 65).Select(i => "S" + i).ToArray();
        foreach (var s in symbols) h.State.Prices[s] = 10;
        var r = await (await h.ConnectAsAsync()).CallAsync("run_scan", new { scan = new { conditions = new[] { "sma(5) > 0" }, symbols } });
        Assert.Equal((60, 5), ((int)r["matched"]!, r["not_checked"]!.AsArray().Count));
    }

    [Fact]
    public async Task Bad_scans_are_explained()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        Task<string> Fail(object scan) => c.FailAsync("save_scan", new { name = "x", scan });
        string[] ok = ["price > 1"], one = ["F"];
        Assert.Contains("exactly one", await Fail(new { conditions = ok }));
        Assert.Contains("exactly one", await Fail(new { conditions = ok, symbols = one, watchlist = "w" }));
        Assert.Contains("1 to 10", await Fail(new { conditions = Array.Empty<string>(), symbols = one }));
        Assert.Contains("not a condition", await Fail(new { conditions = new[] { "buy low" }, symbols = one }));
        Assert.Contains("interval", await Fail(new { conditions = ok, symbols = one, interval = "9d" }));
        Assert.Contains("Fields", await Fail(new { conditions = ok, symbols = one, sort_by = "luck" }));
        Assert.Contains("1 to 100", await Fail(new { conditions = ok, symbols = one, limit = 0 }));
        Assert.Contains("no watchlist", await c.FailAsync("run_scan", new { scan = new { conditions = ok, watchlist = "none" } }));
        Assert.Contains("either 'scan'", await c.FailAsync("run_scan"));
    }
}
