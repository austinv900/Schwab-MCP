using System.Text.Json.Nodes;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class AccountToolTests
{
    [Fact]
    public async Task Balances_and_positions_are_shaped_and_masked()
    {
        await using var h = await StartAsync();
        var client = await h.ConnectAsAsync();
        var balances = await client.CallAsync("get_balances");
        Assert.Equal(74_000m, (decimal)balances["current"]!["liquidationValue"]!);
        Assert.Equal("MARGIN", (string)balances["type"]!);

        var positions = await client.CallAsync("get_positions");
        Assert.Equal(["AAPL", "MSFT"], positions["positions"]!.AsArray().Select(p => (string)p!["symbol"]!));
        Assert.Equal(5000m, (decimal)positions["positions"]![0]!["profit_open"]!);
        Assert.Equal(24_000m, (decimal)positions["market_value"]!);
        Assert.DoesNotContain("11112345", balances.ToJsonString() + positions.ToJsonString());

        Assert.Equal(1, (int)(await client.CallAsync("get_positions", new { symbol = "msft" }))["count"]!);
        Assert.Equal(0, (int)(await client.CallAsync("get_positions", new { symbol = "TSLA" }))["count"]!);
    }

    [Fact]
    public async Task Short_positions_are_negative()
    {
        await using var h = await StartAsync();
        h.State["alice"].Accounts[0].Hold("TSLA  300117P00200000", "OPTION", -2, 3, 2, "TSLA");
        var p = (await (await h.ConnectAsAsync()).CallAsync("get_positions", new { symbol = "TSLA" }))["positions"]![0]!;
        Assert.Equal((-2m, 200m, "TSLA"), ((decimal)p["quantity"]!, (decimal)p["profit_open"]!, (string)p["underlying"]!));
    }

    [Fact]
    public async Task With_several_accounts_the_user_has_to_choose()
    {
        await using var h = await StartAsync();
        var client = await h.ConnectAsAsync("bob");
        Assert.Contains("****6789, ****9999", await client.FailAsync("get_balances"));
        Assert.Equal("****9999", (string)(await client.CallAsync("get_balances", new { account = "9999" }))["account"]!);
        Assert.Equal("****9999", (string)(await client.CallAsync("get_balances", new { account = "****9999" }))["account"]!);
        Assert.Equal("****6789", (string)(await client.CallAsync("get_balances", new { account = "HASHBOB1" }))["account"]!);
        Assert.Contains("No account matches", await client.FailAsync("get_balances", new { account = "1234" }));
    }

    [Fact]
    public async Task Accounts_with_the_same_last_digits_need_the_full_id()
    {
        await using var h = await StartAsync();
        h.State["bob"].Accounts.Add(new("33339999", "HASHBOB3"));
        Assert.Contains("More than one", await (await h.ConnectAsAsync("bob")).FailAsync("get_balances", new { account = "9999" }));
    }

    [Fact]
    public async Task A_login_without_accounts_is_explained()
    {
        await using var h = await StartAsync();
        h.State["bob"].Accounts.Clear();
        Assert.Contains("no linked accounts", await (await h.ConnectAsAsync("bob")).FailAsync("get_balances"));
    }

    [Fact]
    public async Task Transactions_are_filtered_and_newest_first()
    {
        await using var h = await StartAsync();
        foreach (var (type, day) in new[] { ("TRADE", 1), ("DIVIDEND_OR_INTEREST", 3), ("TRADE", 2) })
            h.State["alice"].Accounts[0].Transactions.Add(new JsonObject { ["activityId"] = day, ["type"] = type, ["time"] = $"2026-12-0{day}T10:00:00+0000", ["accountNumber"] = "11112345", ["netAmount"] = day });
        var client = await h.ConnectAsAsync();
        var all = await client.CallAsync("get_transactions");
        Assert.Equal([3, 2, 1], all["transactions"]!.AsArray().Select(t => (int)t!["activityId"]!));
        Assert.DoesNotContain("11112345", all.ToJsonString());

        var trades = await client.CallAsync("get_transactions", new { types = new[] { "trade" }, limit = 1, symbol = "aapl", from = "2026-01-01", to = "2026-12-31" });
        Assert.Equal((2, 1), ((int)trades["total"]!, trades["transactions"]!.AsArray().Count));
        var query = Uri.UnescapeDataString(h.State.CallsTo("GET", "/transactions").Last().Query);
        Assert.Contains("types=TRADE&startDate=2026-01-01T00:00:00.000Z&endDate=2026-12-31T00:00:00.000Z&symbol=AAPL", query);
    }

    [Theory]
    [InlineData("""{"from":"2024-01-01","to":"2026-01-01"}""", "one year")]
    [InlineData("""{"from":"2026-02-01","to":"2026-01-01"}""", "before")]
    [InlineData("""{"from":"soon"}""", "ISO-8601")]
    [InlineData("""{"types":["gifts"]}""", "not a valid transaction type")]
    [InlineData("""{"limit":0}""", "from 1 to 500")]
    [InlineData("""{"symbol":"A,B"}""", "not a valid symbol")]
    public async Task Bad_transaction_requests_never_reach_Schwab(string args, string message)
    {
        await using var h = await StartAsync();
        Assert.Contains(message, await (await h.ConnectAsAsync()).FailAsync("get_transactions", JsonNode.Parse(args)));
        Assert.Empty(h.State.CallsTo("GET", "/transactions"));
    }

    [Fact]
    public async Task Status_reports_the_lowest_limit_that_applies()
    {
        await using var h = await StartAsync();
        var plain = await (await h.ConnectAsAsync()).CallAsync("get_connection_status");
        Assert.Equal(("10000", true), ((string)plain["max_order_cost"]!, (bool)plain["can_trade"]!));
        Assert.InRange((double)plain["hours_left"]!, 167.9, 168);
        Assert.Equal("250", (string)(await (await h.ConnectAsAsync(extra: ("max_order_cost", "250"))).CallAsync("get_connection_status"))["max_order_cost"]!);
        var reader = await (await h.ConnectAsAsync(trade: false)).CallAsync("get_connection_status");
        Assert.False((bool)reader["can_trade"]!);
        Assert.Null(reader["max_order_cost"]);
    }
}
