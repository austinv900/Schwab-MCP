using System.Text.Json.Nodes;
using SchwabMcp.FakeSchwab;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class AnalysisToolTests
{
    [Fact]
    public async Task Studies_are_listed_and_calculated()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var list = await c.CallAsync("list_studies");
        Assert.True(list["studies"]!.AsArray().Count >= 20);
        // Every documented example has to work as written.
        foreach (var chunk in list["studies"]!.AsArray().Select(s => (string)s!["usage"]!).Chunk(10))
        {
            var r = await c.CallAsync("calculate_studies", new { symbol = "AAPL", studies = chunk, bars = 3 });
            Assert.Equal(3, r["rows"]!.AsArray().Count);
            Assert.All(r["rows"]!.AsArray(), row => Assert.Equal(r["columns"]!.AsArray().Count, row!.AsArray().Count));
            Assert.Null(r["note"]);
        }
        foreach (var example in list["condition_examples"]!.AsArray()) await c.CallAsync("run_scan", new { scan = new { conditions = new[] { (string)example! }, symbols = new[] { "AAPL" } } });

        Assert.Contains("1 to 10", await c.FailAsync("calculate_studies", new { symbol = "AAPL", studies = Array.Empty<string>() }));
        Assert.Contains("no candles", await c.FailAsync("calculate_studies", new { symbol = "NOPE", studies = new[] { "rsi" } }));
        Assert.Contains("no study", await c.FailAsync("calculate_studies", new { symbol = "AAPL", studies = new[] { "magic" } }));
    }

    [Fact]
    public async Task Volume_profile()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("get_volume_profile", new { symbol = "AAPL", levels = 10 });
        Assert.Equal(10, r["levels"]!.AsArray().Count);
        Assert.InRange((decimal)r["busiest_price"]!, (decimal)r["value_area_low"]!, (decimal)r["value_area_high"]!);
        Assert.Contains("5 to 100", await c.FailAsync("get_volume_profile", new { symbol = "AAPL", levels = 1 }));
        Assert.Contains("no volume", await c.FailAsync("get_volume_profile", new { symbol = "NOPE" }));
    }

    [Fact]
    public async Task Symbol_overview()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("analyze_symbol", new { symbol = "AAPL" });
        Assert.Equal((200m, 1.5m, 30m), ((decimal)r["quote"]!["last"]!, (decimal)r["relative_volume"]!, (decimal)r["company"]!["pe_ratio"]!));
        Assert.NotNull(r["trend"]!["sma_200"]!["value"]);
        Assert.InRange((double)r["momentum"]!["rsi"]!, 0, 100);
        Assert.Contains("no quote", await c.FailAsync("analyze_symbol", new { symbol = "NOPE" }));
        Assert.Contains("analyze_option_strategy", await c.FailAsync("analyze_symbol", new { symbol = ".AAPL270115C200" }));
        h.State.Prices["NEW"] = 5;
        h.State.Candles["NEW"] = [FakeMarket.Candle(DateTimeOffset.UtcNow.AddDays(-1), 5, 5, 5, 5, 10)];
        Assert.Contains("Only 1 daily", (string)(await c.CallAsync("analyze_symbol", new { symbol = "NEW" }))["note"]!);
    }

    [Fact]
    public async Task Exposure_combines_shares_and_options()
    {
        await using var h = await StartAsync();
        var call = FakeMarket.OptionSymbol("AAPL", FakeMarket.Expiry(1), 'C', 200);
        h.State["alice"].Accounts[0].Hold(call, "OPTION", -2, 5, 5, "AAPL").Hold("FUNDX", "MUTUAL_FUND", 10, 100, 100);
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("get_exposure");
        var apple = r["by_underlying"]!.AsArray().Single(u => (string)u!["symbol"]! == "AAPL")!;
        Assert.Equal((0m, 1.2m), ((decimal)apple["delta_in_shares"]!, (decimal)apple["beta"]!)); // 100 shares less 2 × 100 × 0.5
        Assert.Equal((10m, -20m), ((decimal)r["theta_per_day"]!, (decimal)r["vega"]!));
        Assert.Equal(8m, (decimal)r["beta_weighted_delta_in_spy_shares"]!); // MSFT: 4000 × 1.2 / 600
        Assert.Contains("FUNDX", r["without_beta"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(1000m, (decimal)r["by_underlying"]!.AsArray().Single(u => (string)u!["symbol"]! == "FUNDX")!["delta_value"]!);
    }

    [Fact]
    public async Task Exposure_of_an_empty_account_and_of_all_accounts()
    {
        await using var h = await StartAsync();
        h.State["bob"].Accounts[1].Hold("TSLA", "EQUITY", -4, 250, 250);
        var c = await h.ConnectAsAsync("bob");
        Assert.Equal(-1000m, (decimal)(await c.CallAsync("get_exposure"))["short_exposure"]!);
        Assert.Empty((await c.CallAsync("get_exposure", new { account = "6789" }))["by_underlying"]!.AsArray());
    }

    [Fact]
    public async Task Performance_reads_far_enough_back()
    {
        await using var h = await StartAsync();
        var account = h.State["alice"].Accounts[0];
        void Trade(int daysAgo, decimal amount, decimal price, string effect) => account.Transactions.Add(new JsonObject
        {
            ["activityId"] = daysAgo, ["type"] = "TRADE", ["time"] = DateTimeOffset.UtcNow.AddDays(-daysAgo).ToString("yyyy-MM-ddTHH:mm:sszz00"),
            ["transferItems"] = new JsonArray(new JsonObject { ["instrument"] = new JsonObject { ["assetType"] = "EQUITY", ["symbol"] = "F" }, ["amount"] = amount, ["cost"] = -amount * price, ["positionEffect"] = effect }),
        });
        Trade(300, 30, 10, "OPENING");
        Trade(5, -10, 13, "CLOSING");
        Trade(4, -10, 9, "CLOSING");
        var c = await h.ConnectAsAsync();
        var r = await c.CallAsync("get_performance", new { trades = 1 });
        Assert.Equal((20m, 2, 50m, 3m), ((decimal)r["realized_profit"]!, (int)r["closed_trades"]!, (decimal)r["win_rate_percent"]!, (decimal)r["profit_factor"]!));
        Assert.Single(r["trades"]!.AsArray());
        // Two overlapping requests of at most a year each, without counting a trade twice.
        Assert.Equal(2, h.State.CallsTo("GET", "/transactions").Count());
        Assert.Contains("one year", await c.FailAsync("get_performance", new { from = "2020-01-01" }));
        Assert.Contains("0 to 200", await c.FailAsync("get_performance", new { trades = -1 }));
        Assert.Contains("before", await c.FailAsync("get_performance", new { from = "2026-02-01", to = "2026-01-01" }));
        account.Transactions.RemoveAt(0);
        Assert.Equal("F", (string)(await c.CallAsync("get_performance"))["unknown_cost"]![0]!);
    }
}
