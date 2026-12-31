using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using SchwabMcp.FakeSchwab;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

/// <summary>What must hold for every tool. A new tool fails the build until it is added here.</summary>
public sealed class EveryToolTests
{
    private const string Hook = "https://hooks.example.com/hook-secret";
    private static string Opt(decimal strike) => FakeMarket.OptionSymbol("AAPL", FakeMarket.Expiry(1), 'C', strike);
    private static readonly object Order = new { legs = new[] { new { symbol = "F", action = "buy", quantity = 1 } }, order_type = "limit", price = 9 };
    private static readonly string[] F = ["F"];
    private static readonly object Scan = new { conditions = new[] { "price > 1" }, symbols = F };

    private sealed record Prepared(string OrderId, long AlertId, string HookId);
    private sealed record Case(Func<Prepared, object?> Args, bool NeedsSchwab = true);
    private static Case With(object? args, bool schwab = true) => new(_ => args, schwab);

    private static readonly Dictionary<string, Case> Cases = new()
    {
        ["get_connection_status"] = With(null, false),
        ["list_accounts"] = With(null),
        ["get_balances"] = With(null),
        ["get_positions"] = With(null),
        ["get_transactions"] = With(null),
        ["disconnect"] = With(null, false),
        ["preview_order"] = With(new { order = Order }),
        ["place_order"] = With(new { order = Order }),
        ["replace_order"] = new(p => new { order_id = p.OrderId, price = 8 }),
        ["cancel_order"] = new(p => new { order_id = p.OrderId }),
        ["close_position"] = With(new { symbol = "AAPL" }),
        ["roll_option_position"] = With(new { symbol = Opt(210), order_type = "market", new_strike = 220 }),
        ["list_orders"] = With(null),
        ["get_order"] = new(p => new { order_id = p.OrderId }),
        ["get_quotes"] = With(new { symbols = F }),
        ["get_price_history"] = With(new { symbol = "F" }),
        ["get_movers"] = With(null),
        ["get_market_hours"] = With(null),
        ["search_instruments"] = With(new { query = "AAPL" }),
        ["get_fundamentals"] = With(new { symbols = F }),
        ["get_option_expirations"] = With(new { symbol = "AAPL" }),
        ["get_option_chain"] = With(new { symbol = "AAPL" }),
        ["analyze_option_strategy"] = With(new { legs = new[] { new { symbol = Opt(200), quantity = 1 } } }),
        ["calculate_theoretical_price"] = With(new { type = "call", underlying_price = 100, strike = 100, days = 30, volatility = 20 }, false),
        ["get_market_depth"] = With(new { symbol = "F", venue = "nyse", wait_seconds = 1 }),
        ["get_news_headlines"] = With(new { symbols = F, wait_seconds = 1 }),
        ["get_futures_chart"] = With(new { symbol = "/ES", wait_seconds = 1 }),
        ["get_account_activity"] = With(new { wait_seconds = 1 }),
        ["list_studies"] = With(null, false),
        ["calculate_studies"] = With(new { symbol = "F", studies = new[] { "sma(5)" } }),
        ["get_volume_profile"] = With(new { symbol = "F" }),
        ["analyze_symbol"] = With(new { symbol = "F" }),
        ["get_exposure"] = With(null),
        ["get_performance"] = With(null),
        ["list_watchlists"] = With(null, false),
        ["get_watchlist"] = With(new { name = "w" }),
        ["save_watchlist"] = With(new { name = "new", symbols = F }, false),
        ["delete_watchlist"] = With(new { name = "w" }, false),
        ["run_scan"] = With(new { name = "s" }),
        ["list_scans"] = With(null, false),
        ["save_scan"] = With(new { name = "new", scan = Scan }, false),
        ["delete_scan"] = With(new { name = "s" }, false),
        ["create_alert"] = With(new { symbol = "F", conditions = new[] { "price > 100" } }),
        ["list_alerts"] = With(new { status = "all" }, false),
        ["delete_alert"] = new(p => new { id = p.AlertId }, false),
        ["get_triggered_alerts"] = With(null, false),
        ["register_webhook"] = With(new { url = Hook + "2", events = new[] { "order.filled" }, headers = new { Authorization = "Bearer hook-secret" } }),
        ["list_webhooks"] = With(null, false),
        ["test_webhook"] = new(p => new { id = p.HookId }, false),
        ["delete_webhook"] = new(p => new { id = p.HookId }, false),
    };

    public static TheoryData<string> Names => [.. Cases.Keys];

    private static async Task<(McpClient Client, Tokens Tokens, Prepared Prepared)> PrepareAsync(Harness h)
    {
        h.State["alice"].Accounts[0].Hold(Opt(210), "OPTION", 1, 5, 5, "AAPL");
        var tokens = await h.SignInAsync();
        var c = await h.ConnectAsync(tokens.Access);
        await c.CallAsync("save_watchlist", new { name = "w", symbols = F });
        await c.CallAsync("save_scan", new { name = "s", scan = Scan });
        var alert = await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 100" } });
        var hook = await c.CallAsync("register_webhook", new { url = Hook, events = new[] { "alert.triggered" }, headers = new { Authorization = "Bearer hook-secret" } });
        var order = await c.CallAsync("place_order", new { order = Order });
        return (c, tokens, new((string)order["order_id"]!, (long)alert["created"]!["id"]!, (string)hook["id"]!));
    }

    private static Task<Harness> StartAsync() => Harness.StartAsync(services: s => s.AddHttpClient(SchwabMcp.Server.Webhooks.WebhookSender.ClientName).ConfigurePrimaryHttpMessageHandler(() => new Offline()), settings: ("ALLOWED_WEBHOOK_HOSTS", "hooks.example.com"));

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException();
    }

    private static void NothingSecretIn(string text, Harness h, Tokens t)
    {
        string[] secrets = ["secret-alice", "11112345", "hook-secret", Key, t.Access, t.Refresh, .. h.State.AccessTokens.Keys, .. h.State.RefreshTokens.Keys];
        foreach (var s in secrets) Assert.DoesNotContain(s, text);
    }

    [Fact]
    public async Task The_table_matches_the_server_and_every_tool_is_described()
    {
        await using var h = await StartAsync();
        var tools = await (await h.ConnectAsAsync()).ListToolsAsync(cancellationToken: Ct);
        Assert.Equal(Cases.Keys.Order(), tools.Select(t => t.Name).Order());
        Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Description)));
        // Clients use this to decide whether to ask the user first.
        string[] trading = ["place_order", "replace_order", "cancel_order", "close_position", "roll_option_position"];
        Assert.All(tools.Where(t => trading.Contains(t.Name)), t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint is not true && t.ProtocolTool.Annotations?.DestructiveHint is not false, t.Name));
    }

    [Theory, MemberData(nameof(Names))]
    public async Task Works_without_showing_secrets(string tool)
    {
        await using var h = await StartAsync();
        var (c, tokens, prepared) = await PrepareAsync(h);
        var (ok, text) = await c.TryCallAsync(tool, Cases[tool].Args(prepared));
        Assert.True(ok, text);
        Assert.IsType<JsonObject>(JsonNode.Parse(text));
        NothingSecretIn(text, h, tokens);
        NothingSecretIn(h.Logs.All, h, tokens);
    }

    [Theory, MemberData(nameof(Names))]
    public async Task Fails_cleanly_when_Schwab_does(string tool)
    {
        await using var h = await StartAsync();
        var (c, tokens, prepared) = await PrepareAsync(h);
        foreach (var method in new[] { "GET", "POST", "PUT", "DELETE" })
            foreach (var api in new[] { "trader", "marketdata" }) h.State.On($"{method} /{api}/*", 500, """{"message":"stack trace of 11112345"}""");
        await h.Fake.Streamer.DropAllAsync();
        var (ok, text) = await c.TryCallAsync(tool, Cases[tool].Args(prepared));
        Assert.True(ok != Cases[tool].NeedsSchwab, text);
        if (!ok) Assert.Contains("Schwab", text);
        Assert.DoesNotContain($"invoking '{tool}'.", text); // how the SDK words an unexpected exception
        NothingSecretIn(text, h, tokens);
    }

    [Theory, MemberData(nameof(Names))]
    public async Task Asks_to_sign_in_again_when_the_login_was_revoked(string tool)
    {
        await using var h = await StartAsync();
        var (c, tokens, prepared) = await PrepareAsync(h);
        h.State.AccessTokens.Clear();
        h.State.RefreshTokens.Clear();
        var (ok, text) = await c.TryCallAsync(tool, Cases[tool].Args(prepared));
        Assert.True(ok != Cases[tool].NeedsSchwab, text);
        if (!ok) Assert.Contains("sign in again", text);
        NothingSecretIn(text, h, tokens);
    }

    [Theory, MemberData(nameof(Names))]
    public async Task Is_closed_to_anyone_without_a_token(string tool)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        foreach (var token in new[] { null, "made-up" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = new JsonObject() } }.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            using var r = await http.SendAsync(request, Ct);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, r.StatusCode);
        }
        Assert.Empty(h.State.Calls);
    }
}
