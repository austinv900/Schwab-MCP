using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using SchwabMcp.FakeSchwab;
using SchwabMcp.Server.Alerts;
using SchwabMcp.Server.Storage;
using SchwabMcp.Server.Webhooks;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class WebhookTests
{
    private const string Url = "https://bot.example.com/hook-secret", Allowed = "bot.example.com,http://my-bot:9000";
    private const string Orders = "/trader/v1/orders";

    private sealed record Call(string Url, string Id, string Timestamp, string Signature, string Body, string? Login, string? Custom)
    {
        public JsonNode Json => JsonNode.Parse(Body)!;
        public string Type => (string)Json["type"]!;
    }

    private sealed class Bot : HttpMessageHandler
    {
        public ConcurrentQueue<Call> Calls { get; } = new();
        public Func<HttpResponseMessage> Reply { get; set; } = () => new(HttpStatusCode.OK);
        public string[] Types => [.. Calls.Select(c => c.Type)];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            string Header(string name) => r.Headers.GetValues(name).Single();
            Calls.Enqueue(new(r.RequestUri!.ToString(), Header("webhook-id"), Header("webhook-timestamp"), Header("webhook-signature"), await r.Content!.ReadAsStringAsync(ct), r.Headers.Authorization?.ToString(), r.Headers.TryGetValues("X-Bot", out var x) ? x.Single() : null));
            return Reply();
        }
    }

    // Checks happen when the test asks, except where a test sets a short interval.
    private static Task<Harness> Start(Bot bot, bool fakeClock = false, string? folder = null, FakeSchwabServer? fake = null, string allowed = Allowed, string interval = "3600") => StartAsync(fakeClock, folder, fake,
        s => s.AddHttpClient(WebhookSender.ClientName).ConfigurePrimaryHttpMessageHandler(() => bot), ("ALLOWED_WEBHOOK_HOSTS", allowed), ("ORDER_CHECK_SECONDS", interval));

    private static async Task Tick(Harness h)
    {
        await h.Service<OrderWatcher>().CheckAsync(Ct);
        await h.Service<WebhookSender>().SendDueAsync(Ct);
        // The background sender may have picked it up first.
        await EventuallyAsync(() => h.Service<WebhookStore>().Due().Count == 0, "the queue emptying");
    }

    private static Task<JsonNode> Register(McpClient c, params string[] events) => c.CallAsync("register_webhook", new { url = Url, events });
    private static async Task<string> Buy(McpClient c, string type = "limit", int quantity = 10) =>
        (string)(await c.CallAsync("place_order", new { order = new { legs = new[] { new { symbol = "F", action = "buy", quantity } }, order_type = type, price = type == "limit" ? 9 : (int?)null } }))["order_id"]!;

    private static JsonObject Order(Harness h, string id) => h.State["alice"].Accounts[0].Orders.Single(o => o["orderId"]!.ToString() == id);
    private static void Set(JsonObject order, string status, int filled) { order["status"] = status; order["filledQuantity"] = filled; }

    [Fact]
    public async Task A_fill_is_reported_once_and_signed()
    {
        var bot = new Bot();
        await using var h = await Start(bot);
        var c = await h.ConnectAsAsync();
        var before = await Buy(c, "market");
        var made = await Register(c, "order.filled");
        var id = await Buy(c);
        await Tick(h);
        Assert.Empty(bot.Calls); // the old fill is not news, and nothing else was asked for

        Set(Order(h, id), "FILLED", 10);
        await Task.WhenAll(Tick(h), Tick(h));
        await Tick(h);
        var call = Assert.Single(bot.Calls);
        Assert.Equal((Url, "order.filled", id), (call.Url, call.Type, (string)call.Json["data"]!["order_id"]!));
        Assert.Equal($"Order filled: buy 10 F (order {id}, account ****2345)", (string)call.Json["text"]!);
        Assert.Equal(call.Id, (string)call.Json["id"]!);
        Assert.DoesNotContain("11112345", call.Body);
        // Checked here the way a receiver would.
        var key = Convert.FromBase64String(((string)made["secret"]!)["whsec_".Length..]);
        Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{call.Id}.{call.Timestamp}.{call.Body}"))), call.Signature);
        Assert.NotEqual(before, id);
    }

    [Fact]
    public async Task Every_change_of_an_order_has_its_event()
    {
        var bot = new Bot();
        await using var h = await Start(bot);
        var c = await h.ConnectAsAsync();
        await Register(c, "order.*");
        var (a, b, d, e) = (await Buy(c), await Buy(c), await Buy(c), await Buy(c));
        await Tick(h);
        Assert.Equal(Enumerable.Repeat("order.placed", 4), bot.Types);
        async Task<string[]> After(string id, string status, int filled)
        {
            bot.Calls.Clear();
            Set(Order(h, id), status, filled);
            await Tick(h);
            return bot.Types;
        }
        Assert.Equal(["order.partially_filled"], await After(a, "WORKING", 4));
        Assert.Contains("4 so far", (string)bot.Calls.Single().Json["text"]!);
        Assert.Equal(["order.partially_filled"], await After(a, "WORKING", 6));
        Assert.Empty(await After(a, "QUEUED", 6)); // steps in between are not reported
        Assert.Equal(["order.filled"], await After(a, "FILLED", 10));
        Assert.Equal(["order.partially_filled", "order.canceled"], await After(b, "CANCELED", 3));
        Assert.Equal(["order.rejected"], await After(d, "REJECTED", 0));
        Assert.Equal(["order.expired"], await After(e, "EXPIRED", 0));

        // Placed and filled between two checks.
        bot.Calls.Clear();
        await Buy(c, "market");
        await Tick(h);
        Assert.Equal(["order.placed", "order.filled"], bot.Types);
        var old = await Buy(c);
        await Tick(h);
        Assert.Equal(["order.replaced"], await After(old, "REPLACED", 0));
    }

    [Fact]
    public async Task Exits_are_watched_but_not_announced()
    {
        var bot = new Bot();
        await using var h = await Start(bot);
        var c = await h.ConnectAsAsync();
        await Register(c, "order.*");
        var id = await Buy(c);
        JsonObject Exit(int n, string status) => new() { ["orderId"] = n, ["status"] = status, ["orderStrategyType"] = "SINGLE", ["filledQuantity"] = 0 };
        Order(h, id)["childOrderStrategies"] = new JsonArray(new JsonObject { ["orderStrategyType"] = "OCO", ["childOrderStrategies"] = new JsonArray(Exit(71, "AWAITING_PARENT_ORDER"), Exit(72, "AWAITING_PARENT_ORDER")) });
        await Tick(h);
        Assert.Equal(["order.placed"], bot.Types);
        bot.Calls.Clear();
        var exits = Order(h, id)["childOrderStrategies"]![0]!["childOrderStrategies"]!.AsArray();
        Set(exits[0]!.AsObject(), "FILLED", 10);
        Set(exits[1]!.AsObject(), "CANCELED", 0);
        await Tick(h);
        Assert.Equal(["order.filled", "order.canceled"], bot.Types);
    }

    [Fact]
    public async Task Nothing_is_lost_or_repeated_over_a_restart()
    {
        var folder = Directory.CreateTempSubdirectory("schwab-hooks-").FullName;
        var bot = new Bot();
        string first, second;
        await using (var fake = await FakeSchwabServer.StartAsync())
        {
            var h = await Start(bot, folder: folder, fake: fake);
            var c = await h.ConnectAsAsync();
            await Register(c, "order.filled");
            (first, second) = (await Buy(c), await Buy(c));
            await h.Service<OrderWatcher>().CheckAsync(Ct);
            Set(Order(h, first), "FILLED", 10);
            await Tick(h);
            await h.App.DisposeAsync();
            Set(Order(h, second), "FILLED", 10); // while the server is down
            await using var again = await Start(bot, folder: folder, fake: fake);
            await Tick(again);
            Assert.Equal([first, second], bot.Calls.Select(x => (string)x.Json["data"]!["order_id"]!));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task Old_open_orders_stay_watched_and_old_closed_ones_are_not_news()
    {
        var bot = new Bot();
        await using var h = await Start(bot);
        var c = await h.ConnectAsAsync();
        string Ago(int days) => DateTimeOffset.UtcNow.AddDays(-days).ToString("yyyy-MM-ddTHH:mm:ss+0000", System.Globalization.CultureInfo.InvariantCulture);
        var (open, closed) = (await Buy(c), await Buy(c));
        Order(h, open)["enteredTime"] = Ago(100);
        Order(h, closed)["enteredTime"] = Ago(120);
        Set(Order(h, closed), "FILLED", 10);
        await Register(c, "order.*");
        await Tick(h);
        Assert.Empty(bot.Calls);
        Set(Order(h, open), "FILLED", 10);
        await Tick(h);
        Assert.Equal(["order.filled"], bot.Types);
        // From now on only the last day is asked for.
        await Tick(h);
        var from = DateTimeOffset.Parse(Param("http://x" + h.State.CallsTo("GET", Orders).Last().Query, "fromEnteredTime"));
        Assert.InRange((DateTimeOffset.UtcNow - from).TotalDays, 0.9, 1.1);
        await Tick(h);
        Assert.Single(bot.Calls);
    }

    [Fact]
    public async Task Failed_deliveries_are_retried_with_the_same_id()
    {
        var bot = new Bot { Reply = () => new(HttpStatusCode.InternalServerError) };
        await using var h = await Start(bot, fakeClock: true);
        var c = await h.ConnectAsAsync();
        await Register(c, "order.placed");
        await Buy(c);
        await h.Service<OrderWatcher>().CheckAsync(Ct);
        var sender = h.Service<WebhookSender>();
        await sender.SendDueAsync(Ct);
        await sender.SendDueAsync(Ct);
        Assert.Single(bot.Calls); // not due again yet
        var shown = (await c.CallAsync("list_webhooks"))["webhooks"]![0]!;
        Assert.Equal(("The address answered 500.", 1), ((string)shown["last_result"]!, (int)shown["waiting"]!));
        bot.Reply = () => new(HttpStatusCode.NoContent);
        h.Clock!.Advance(TimeSpan.FromSeconds(11)); // the background sender may be the one that sends it
        await sender.SendDueAsync(Ct);
        await EventuallyAsync(() => h.Service<WebhookStore>().Waiting((string)shown["id"]!) == 0, "the retry");
        Assert.All(bot.Calls, x => Assert.Equal(bot.Calls.First().Id, x.Id));
        Assert.InRange(bot.Calls.Count, 2, 3);
        await EventuallyAsync(() => h.Service<WebhookStore>().All().Single().LastResult == "delivered", "the result");
    }

    [Fact]
    public async Task Deliveries_are_given_up_after_the_last_attempt()
    {
        await using var h = await Start(new Bot());
        var store = h.Service<WebhookStore>();
        var hook = store.Save("u", Url, ["order.filled"]);
        store.Publish("u", [new("order.filled", "x", null), new("order.expired", "not wanted", null)]);
        var d = Assert.Single(store.Due());
        for (var i = 0; i < WebhookStore.RetryAfter.Length; i++) Assert.True(store.Finish(d with { Attempts = i }, false));
        Assert.Equal(1, store.Waiting(hook.Id));
        Assert.False(store.Finish(d with { Attempts = WebhookStore.RetryAfter.Length }, false));
        Assert.Equal(0, store.Waiting(hook.Id));
    }

    [Theory]
    [InlineData(302, "answered 302")] // a redirect could lead anywhere, so it is not followed
    [InlineData(0, "could not be reached")]
    [InlineData(-1, "in time")]
    public async Task Test_webhook_reports_problems(int status, string expected)
    {
        var bot = new Bot();
        await using var h = await Start(bot);
        var c = await h.ConnectAsAsync();
        var id = (string)(await Register(c, "*"))["id"]!;
        Assert.True((bool)(await c.CallAsync("test_webhook", new { id }))["delivered"]!);
        Assert.Equal(["webhook.test"], bot.Types);
        bot.Reply = () => status switch { 0 => throw new HttpRequestException(), -1 => throw new TaskCanceledException(), _ => new((HttpStatusCode)status) { Headers = { Location = new Uri("https://evil.example.com/") } } };
        Assert.Contains(expected, (string)(await c.CallAsync("test_webhook", new { id }))["problem"]!);
    }

    [Theory]
    [InlineData("http://bot.example.com/x")]
    [InlineData("https://my-bot:9000/x")]
    [InlineData("http://my-bot:9001/x")]
    [InlineData("https://evil.example.com/x")]
    [InlineData("https://bot.example.com.evil.com/x")]
    [InlineData("https://bot.example.com@evil.com/x")]
    [InlineData("https://user:pass@bot.example.com/x")]
    [InlineData("https://bot.example.com:8443/x")]
    [InlineData("https://127.0.0.1/x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("nonsense")]
    public async Task Only_allowed_addresses_can_be_registered(string url)
    {
        await using var h = await Start(new Bot());
        var c = await h.ConnectAsAsync();
        Assert.Contains("must start with", await c.FailAsync("register_webhook", new { url, events = new[] { "*" } }));
        await c.CallAsync("register_webhook", new { url = "http://my-bot:9000/x", events = new[] { "*" } }); // plain http, because the owner listed it
    }

    [Fact]
    public async Task Bad_registrations_are_refused()
    {
        await using (var off = await StartAsync())
            Assert.Contains("ALLOWED_WEBHOOK_HOSTS", await (await off.ConnectAsAsync()).FailAsync("register_webhook", new { url = Url, events = new[] { "*" } }));
        await using var h = await Start(new Bot());
        var c = await h.ConnectAsAsync();
        Assert.Contains("not an event", await c.FailAsync("register_webhook", new { url = Url, events = new[] { "order.exploded" } }));
        Assert.Contains("not an event", await c.FailAsync("register_webhook", new { url = Url, events = new[] { "nothing.*" } }));
        Assert.Contains("at least one", await c.FailAsync("register_webhook", new { url = Url, events = Array.Empty<string>() }));
        h.State.On("GET " + Orders, 500);
        Assert.Contains("Schwab", await c.FailAsync("register_webhook", new { url = Url, events = new[] { "order.filled" } }));
        Assert.Empty((await c.CallAsync("list_webhooks"))["webhooks"]!.AsArray()); // it would have missed changes
        for (var i = 0; i < WebhookStore.MaxPerUser; i++) await c.CallAsync("register_webhook", new { url = Url + i, events = new[] { "alert.triggered" } });
        Assert.Contains("already have", await c.FailAsync("register_webhook", new { url = Url, events = new[] { "alert.triggered" } }));
    }

    [Fact]
    public async Task Registering_again_replaces_the_events_and_the_secret()
    {
        await using var h = await Start(new Bot());
        var c = await h.ConnectAsAsync();
        var first = await Register(c, "order.*");
        var second = await Register(c, "order.filled", "ORDER.FILLED");
        Assert.Equal((string)first["id"]!, (string)second["id"]!);
        Assert.NotEqual((string)first["secret"]!, (string)second["secret"]!);
        var list = (await c.CallAsync("list_webhooks"))["webhooks"]!.AsArray();
        Assert.Equal(["order.filled"], Assert.Single(list)!["events"]!.AsArray().Select(e => (string)e!));
        Assert.Equal("bot.example.com", (string)list[0]!["host"]!);
        Assert.DoesNotContain("whsec_", list.ToJsonString());
    }

    [Fact]
    public async Task Users_only_reach_their_own_webhooks()
    {
        var bot = new Bot();
        await using var h = await Start(bot);
        var (alice, bob) = (await h.ConnectAsAsync("alice"), await h.ConnectAsAsync("bob"));
        var id = (string)(await Register(alice, "*"))["id"]!;
        await bob.CallAsync("register_webhook", new { url = Url + "-bob", events = new[] { "*" } });
        Assert.Contains("no webhook", await bob.FailAsync("test_webhook", new { id }));
        Assert.Contains("no webhook", await bob.FailAsync("delete_webhook", new { id }));
        h.State.On("GET " + Orders, (_, call) => Task.FromResult<Microsoft.AspNetCore.Http.IResult?>(call.User == "bob" ? Microsoft.AspNetCore.Http.Results.StatusCode(400) : null));
        await Buy(alice, "market");
        await Tick(h); // bob's trouble does not stop alice's events
        Assert.Equal([Url, Url], bot.Calls.Select(x => x.Url));
        await alice.CallAsync("delete_webhook", new { id });
        Assert.Contains("no webhook", await alice.FailAsync("delete_webhook", new { id }));
        await Buy(alice, "market");
        await Tick(h);
        Assert.Equal(2, bot.Calls.Count);
        Assert.Empty(h.Service<Database>().Query("SELECT user_id FROM order_watch WHERE user_id = $u", r => r.GetString(0), ("$u", h.IdOf("alice"))));
    }

    [Fact]
    public async Task Alerts_are_sent_too()
    {
        var bot = new Bot();
        await using var h = await Start(bot);
        var c = await h.ConnectAsAsync();
        await Register(c, "alert.triggered");
        await c.CallAsync("create_alert", new { symbol = "F", conditions = new[] { "price > 1" }, note = "Hi" });
        await h.Service<AlertChecker>().CheckAsync(Ct);
        await h.Service<AlertChecker>().CheckAsync(Ct);
        await Tick(h);
        var sent = Assert.Single(bot.Calls).Json;
        Assert.Equal(("F at 10: price > 1 (Hi)", 10m), ((string)sent["content"]!, (decimal)sent["data"]!["price"]!));
        Assert.Empty(h.State.CallsTo("GET", Orders)); // nobody asked for orders
    }

    [Fact]
    public async Task The_end_of_a_login_is_announced_once()
    {
        var bot = new Bot();
        await using var h = await Start(bot, fakeClock: true);
        await Register(await h.ConnectAsAsync(), "login.*");
        await Tick(h);
        Assert.Empty(bot.Calls);
        h.Clock!.Advance(TimeSpan.FromDays(6.5));
        await Tick(h); await Tick(h);
        await EventuallyAsync(() => bot.Types is ["login.ending"], "the warning");
        h.Clock.Advance(TimeSpan.FromDays(1));
        await Tick(h); await Tick(h);
        await EventuallyAsync(() => bot.Types is ["login.ending", "login.ended"], "the end");
        var c = await h.ConnectAsAsync();
        await Tick(h);
        await c.CallAsync("disconnect", new { delete_my_data = true });
        await Tick(h);
        Assert.Equal(2, bot.Calls.Count);
        Assert.Empty(h.Service<WebhookStore>().All());
    }

    [Fact]
    public async Task It_all_happens_by_itself()
    {
        var bot = new Bot();
        await using var h = await Start(bot, interval: "5");
        var c = await h.ConnectAsAsync();
        await Register(c, "order.filled");
        await Buy(c, "market");
        await EventuallyAsync(() => bot.Calls.Count == 1, "the fill arriving");
        // The MCP library's trace output holds whole messages, but Program.cs never lets it through.
        var logs = string.Join('\n', h.Logs.All.Split('\n').Where(l => !l.StartsWith("Trace", StringComparison.Ordinal)));
        Assert.DoesNotContain("hook-secret", logs);
        Assert.DoesNotContain("whsec_", logs);
    }

    [Fact]
    public async Task Addresses_and_secrets_are_encrypted_and_later_bans_are_respected()
    {
        var bot = new Bot();
        await using var h = await Start(bot, allowed: "other.example.com");
        var store = h.Service<WebhookStore>();
        var hook = store.Save(h.IdOf("alice"), Url, ["order.filled"]);
        Assert.DoesNotContain("hook-secret", hook.ToString());
        Assert.DoesNotContain("bot.example", string.Concat(h.Service<Database>().Query("SELECT target FROM webhooks", r => r.GetString(0))));
        Assert.Contains("no longer allows", await h.Service<WebhookSender>().SendAsync(hook, "evt_1", "{}", Ct));
        Assert.Empty(bot.Calls);
    }

    [Fact]
    public async Task Bots_can_ask_for_their_own_headers()
    {
        var bot = new Bot();
        await using var h = await Start(bot);
        var c = await h.ConnectAsAsync();
        var made = await c.CallAsync("register_webhook", new { url = Url, events = new[] { "order.filled" }, headers = new Dictionary<string, string> { ["Authorization"] = "Bearer bot-token", ["X-Bot"] = "a b" } });
        await Buy(c, "market");
        await Tick(h);
        await c.CallAsync("test_webhook", new { id = (string)made["id"]! });
        Assert.All(bot.Calls, x => Assert.Equal(("Bearer bot-token", "a b"), (x.Login, x.Custom)));
        Assert.Equal(2, bot.Calls.Count);

        var shown = await c.CallAsync("list_webhooks");
        Assert.Equal(["Authorization", "X-Bot"], shown["webhooks"]![0]!["headers"]!.AsArray().Select(x => (string)x!));
        Assert.DoesNotContain("bot-token", made.ToJsonString() + shown.ToJsonString() + string.Concat(h.Service<Database>().Query("SELECT target FROM webhooks", r => r.GetString(0))));

        await Register(c, "order.filled"); // without headers: they are gone
        await c.CallAsync("test_webhook", new { id = (string)made["id"]! });
        Assert.Null(bot.Calls.Last().Login);
    }

    [Theory]
    [InlineData("Host", "evil.example.com", "set by this server")]
    [InlineData("content-type", "text/plain", "set by this server")]
    [InlineData("Webhook-Signature", "v1,fake", "set by this server")]
    [InlineData("Transfer-Encoding", "chunked", "set by this server")]
    [InlineData("X Bad", "x", "header name")]
    [InlineData("X-Bad\n", "x", "header name")]
    [InlineData("", "x", "header name")]
    [InlineData("Authorization", "Bearer private\r\nHost: evil", "one line")]
    [InlineData("Authorization", " ", "one line")]
    [InlineData("Authorization", "Bearer priv\u00e9", "one line")]
    public async Task Unsafe_headers_are_refused(string name, string value, string expected)
    {
        await using var h = await Start(new Bot());
        var text = await (await h.ConnectAsAsync()).FailAsync("register_webhook", new { url = Url, events = new[] { "*" }, headers = new Dictionary<string, string> { [name] = value } });
        Assert.Contains(expected, text);
        Assert.DoesNotContain("private", text);
    }

    [Fact]
    public void Headers_are_limited_and_unique()
    {
        Assert.Contains("at most 10", Assert.Throws<ArgumentException>(() => WebhookHeaders.Check(Enumerable.Range(0, 11).ToDictionary(i => "X-" + i, _ => "x"))).Message);
        Assert.Contains("twice", Assert.Throws<ArgumentException>(() => WebhookHeaders.Check(new() { ["X-A"] = "1", ["x-a"] = "2" })).Message);
    }
}
