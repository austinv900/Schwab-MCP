using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using SchwabMcp.Server.Alerts;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class AlertToolTests
{
    private const string Hook = "https://hooks.example.com/abc";

    private sealed class Receiver(Func<HttpResponseMessage> reply) : HttpMessageHandler
    {
        public ConcurrentQueue<(string Url, string Body)> Calls { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Enqueue((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(ct)));
            return reply();
        }
    }

    private static Action<IServiceCollection> Use(Receiver r) => s => s.AddHttpClient(AlertChecker.ClientName).ConfigurePrimaryHttpMessageHandler(() => r);
    private static Task CheckAsync(Harness h) => h.Service<AlertChecker>().CheckAsync(Ct);

    [Fact]
    public async Task An_alert_triggers_once_when_its_condition_becomes_true()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        var made = await c.CallAsync("create_alert", new { symbol = "aapl", conditions = new[] { "price > 210" }, note = "Breakout" });
        Assert.Equal((200m, "active", "AAPL"), ((decimal)made["current_price"]!, (string)made["created"]!["status"]!, (string)made["created"]!["symbol"]!));
        await CheckAsync(h);
        Assert.Empty((await c.CallAsync("get_triggered_alerts"))["alerts"]!.AsArray());
        Assert.NotNull((await c.CallAsync("list_alerts"))["alerts"]![0]!["last_checked"]);

        h.State.Prices["AAPL"] = 211;
        await Task.WhenAll(CheckAsync(h), CheckAsync(h));
        var hit = Assert.Single((await c.CallAsync("get_triggered_alerts"))["alerts"]!.AsArray())!;
        Assert.Equal("AAPL at 211: price > 210", (string)hit["message"]!);
        var calls = h.State.CallsTo("GET", "quotes").Count();
        await CheckAsync(h);
        Assert.Equal(calls, h.State.CallsTo("GET", "quotes").Count()); // finished alerts cost nothing
        Assert.Empty((await c.CallAsync("list_alerts"))["alerts"]!.AsArray());
        Assert.Single((await c.CallAsync("list_alerts", new { status = "all" }))["alerts"]!.AsArray());
        Assert.Empty((await c.CallAsync("get_triggered_alerts", new { since = "2099-01-01T00:00:00Z" }))["alerts"]!.AsArray());
    }

    [Fact]
    public async Task Alerts_are_checked_in_the_background()
    {
        await using var h = await StartAsync(settings: ("ALERT_INTERVAL_SECONDS", "1"));
        var c = await h.ConnectAsAsync();
        await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price < 11" } });
        await EventuallyAsync(() => h.Service<AlertStore>().List(h.IdOf("alice"), "triggered").Count == 1, "the alert triggering by itself");
    }

    [Fact]
    public async Task Studies_and_fundamentals_work_and_candles_are_reused()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        await c.CallAsync("create_alert", new { symbol = "AAPL", conditions = new[] { "price > 1", "rsi(14) > 100" } });
        await c.CallAsync("create_alert", new { symbol = "AAPL", conditions = new[] { "price > 999", "rsi(14) >= 0" }, interval = "1h" });
        await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "pe_ratio < 10", "rsi(14) >= 0" } });
        for (var i = 0; i < 3; i++) await CheckAsync(h);
        Assert.Equal("F", (string)Assert.Single((await c.CallAsync("get_triggered_alerts"))["alerts"]!.AsArray())!["symbol"]!);
        // One load for AAPL and one for F. The hourly alert already failed on its price.
        Assert.Equal(2, h.State.CallsTo("GET", "pricehistory").Count());
    }

    [Fact]
    public async Task Users_only_see_their_own_alerts()
    {
        await using var h = await StartAsync();
        var (alice, bob) = (await h.ConnectAsAsync("alice"), await h.ConnectAsAsync("bob"));
        var id = (long)(await alice.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 1" } }))["created"]!["id"]!;
        await CheckAsync(h);
        Assert.Empty((await bob.CallAsync("list_alerts", new { status = "all" }))["alerts"]!.AsArray());
        Assert.Empty((await bob.CallAsync("get_triggered_alerts"))["alerts"]!.AsArray());
        Assert.Contains("no alert", await bob.FailAsync("delete_alert", new { id }));
        await alice.CallAsync("delete_alert", new { id });
        Assert.Contains("no alert", await alice.FailAsync("delete_alert", new { id }));
    }

    [Fact]
    public async Task One_users_trouble_does_not_stop_the_others()
    {
        await using var h = await StartAsync();
        var (alice, bob) = (await h.ConnectAsAsync("alice"), await h.ConnectAsAsync("bob"));
        foreach (var c in new[] { alice, bob }) await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 1" } });
        h.State.On("GET /marketdata/v1/quotes", (_, call) => Task.FromResult<Microsoft.AspNetCore.Http.IResult?>(call.User == "alice" ? Microsoft.AspNetCore.Http.Results.StatusCode(400) : null));
        await CheckAsync(h);
        Assert.Single((await bob.CallAsync("get_triggered_alerts"))["alerts"]!.AsArray());
        Assert.Single((await alice.CallAsync("list_alerts"))["alerts"]!.AsArray()); // still waiting
    }

    [Fact]
    public async Task Alerts_pause_while_signed_out()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 1" } });
        await c.CallAsync("disconnect");
        await CheckAsync(h);
        c = await h.ConnectAsAsync();
        Assert.Single((await c.CallAsync("list_alerts"))["alerts"]!.AsArray());
        await CheckAsync(h);
        Assert.Single((await c.CallAsync("get_triggered_alerts"))["alerts"]!.AsArray());
        await c.CallAsync("disconnect", new { delete_my_data = true });
        Assert.Empty(h.Service<AlertStore>().List(h.IdOf("alice")));
    }

    [Fact]
    public async Task Alerts_expire()
    {
        await using var h = await StartAsync(fakeClock: true);
        var c = await h.ConnectAsAsync();
        var today = SchwabMcp.Server.Analysis.MarketTime.Day(h.Clock!.GetUtcNow());
        await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 100" }, expires = today.ToString("yyyy-MM-dd") });
        h.Clock.Advance(TimeSpan.FromHours(25));
        await CheckAsync(h);
        Assert.Equal("expired", Assert.Single(h.Service<AlertStore>().List(h.IdOf("alice"))).Status);
    }

    [Theory]
    [InlineData("""{"symbol":"F","conditions":["price ~ 5"]}""", "price ~ 5")]
    [InlineData("""{"symbol":"F","conditions":[]}""", "condition")]
    [InlineData("""{"symbol":"NOPE","conditions":["price > 1"]}""", "NOPE")]
    [InlineData("""{"symbol":"/ES","conditions":["rsi(14) < 30"]}""", "no price history")]
    [InlineData("""{"symbol":"F","conditions":["price > 1"],"interval":"7m"}""", "interval")]
    [InlineData("""{"symbol":"F","conditions":["price > 1"],"expires":"2020-01-01"}""", "expires")]
    [InlineData("""{"symbol":"F","conditions":["price > 1"],"expires":"2099-01-01"}""", "expires")]
    [InlineData("""{"symbol":"F","conditions":["price > 1"],"webhook":"https://hooks.example.com/x"}""", "doesn't allow webhooks")]
    public async Task Bad_alerts_are_refused(string args, string expected)
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        Assert.Contains(expected, await c.FailAsync("create_alert", System.Text.Json.Nodes.JsonNode.Parse(args)));
        Assert.Empty((await c.CallAsync("list_alerts", new { status = "all" }))["alerts"]!.AsArray());
    }

    [Fact]
    public async Task Limits_on_notes_statuses_and_the_number_of_alerts()
    {
        await using var h = await StartAsync();
        var c = await h.ConnectAsAsync();
        Assert.Contains("200 characters", await c.FailAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 1" }, note = new string('x', 201) }));
        Assert.Contains("status", await c.FailAsync("list_alerts", new { status = "odd" }));
        Assert.Contains("since", await c.FailAsync("get_triggered_alerts", new { since = "odd" }));
        for (var i = 0; i < AlertStore.MaxActive; i++) await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 100" } });
        Assert.Contains("already have", await c.FailAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 100" } }));
    }

    [Theory]
    [InlineData("http://hooks.example.com/abc")]
    [InlineData("https://evil.example.com/abc")]
    [InlineData("https://hooks.example.com.evil.com/abc")]
    [InlineData("https://hooks.example.com@evil.com/abc")]
    [InlineData("https://user:pass@hooks.example.com/abc")]
    [InlineData("https://hooks.example.com:8443/abc")]
    [InlineData("https://127.0.0.1/abc")]
    [InlineData("file:///etc/passwd")]
    [InlineData("nonsense")]
    public async Task Webhooks_only_go_to_allowed_hosts(string url)
    {
        await using var h = await StartAsync(settings: ("ALLOWED_ALERT_HOSTS", "hooks.example.com"));
        Assert.Contains("hooks.example.com", await (await h.ConnectAsAsync()).FailAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 1" }, webhook = url }));
    }

    [Fact]
    public async Task A_webhook_is_called_once_and_its_address_stays_private()
    {
        var hook = new Receiver(() => new(HttpStatusCode.OK));
        await using var h = await StartAsync(services: Use(hook), settings: ("ALLOWED_ALERT_HOSTS", "hooks.example.com"));
        var c = await h.ConnectAsAsync();
        var made = await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 1" }, webhook = Hook, note = "Hi" });
        await CheckAsync(h);
        await CheckAsync(h);
        var (url, body) = Assert.Single(hook.Calls);
        Assert.Equal(Hook, url);
        var sent = System.Text.Json.Nodes.JsonNode.Parse(body)!;
        Assert.Equal(("F at 10: price > 1 (Hi)", 10m), ((string)sent["text"]!, (decimal)sent["price"]!));
        // Such addresses usually contain a secret.
        Assert.DoesNotContain("/abc", made.ToJsonString() + await c.CallAsync("list_alerts", new { status = "all" }));
        Assert.DoesNotContain("/abc", h.Logs.All);
    }

    [Theory]
    [InlineData(500, "answered 500")]
    [InlineData(302, "answered 302")] // a redirect could lead anywhere, so it is not followed
    [InlineData(0, "could not be reached")]
    public async Task A_failing_webhook_is_noted_on_the_alert(int status, string expected)
    {
        var hook = new Receiver(() => status == 0 ? throw new HttpRequestException("refused") : new((HttpStatusCode)status) { Headers = { Location = new Uri("https://evil.example.com/") } });
        await using var h = await StartAsync(services: Use(hook), settings: ("ALLOWED_ALERT_HOSTS", "hooks.example.com"));
        var c = await h.ConnectAsAsync();
        await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 1" }, webhook = Hook });
        await CheckAsync(h);
        Assert.Contains(expected, (string)(await c.CallAsync("get_triggered_alerts"))["alerts"]![0]!["message"]!);
        Assert.Single(hook.Calls);
    }

    [Fact]
    public async Task A_host_that_is_no_longer_allowed_is_not_called()
    {
        var hook = new Receiver(() => new(HttpStatusCode.OK));
        await using var h = await StartAsync(services: Use(hook), settings: ("ALLOWED_ALERT_HOSTS", "other.example.com"));
        var c = await h.ConnectAsAsync();
        h.Service<AlertStore>().Create(h.IdOf("alice"), new AlertDefinition("F", ["price > 1"], "1d", null, Hook, DateTimeOffset.UtcNow.AddDays(1)));
        await CheckAsync(h);
        Assert.Empty(hook.Calls);
        Assert.Contains("no longer allowed", (string)(await c.CallAsync("get_triggered_alerts"))["alerts"]![0]!["message"]!);
    }
}
