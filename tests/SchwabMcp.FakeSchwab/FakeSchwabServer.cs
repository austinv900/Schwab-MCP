using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SchwabMcp.FakeSchwab;

/// <summary>
/// A stand-in for Schwab: OAuth, the Trader and Market Data APIs, and the streamer. Behaviour follows what schwab-py's
/// live tests record about the real service.
/// </summary>
public sealed class FakeSchwabServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string? _publicUrl;
    public FakeState State { get; } = new();
    public FakeStreamer Streamer { get; }
    public string Url { get; private set; } = "";

    private FakeSchwabServer(WebApplication app, string? publicUrl)
    {
        _app = app;
        _publicUrl = publicUrl;
        Streamer = new FakeStreamer(State);
    }

    public static async Task<FakeSchwabServer> StartAsync(int port = 0, string address = "127.0.0.1", string? publicUrl = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Parse(address), port));
        var fake = new FakeSchwabServer(builder.Build(), publicUrl);
        fake.Map();
        await fake._app.StartAsync();
        fake.Url = publicUrl ?? fake._app.Urls.First();
        return fake;
    }

    public async ValueTask DisposeAsync()
    {
        await Streamer.DropAllAsync();
        await _app.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(1)).Token);
        await _app.DisposeAsync();
    }

    private static IResult Error(int status, string message) => Results.Json(new { message, errors = new[] { message } }, statusCode: status);

    private void Map()
    {
        _app.UseWebSockets();
        _app.Use(async (context, next) =>
        {
            if (context.WebSockets.IsWebSocketRequest) { await Streamer.HandleAsync(await context.WebSockets.AcceptWebSocketAsync()); return; }
            context.Request.EnableBuffering();
            var path = context.Request.Path.Value!;
            JsonNode? body = null;
            if (context.Request.HasJsonContentType() && context.Request.ContentLength > 0)
            {
                body = await JsonNode.ParseAsync(context.Request.Body);
                context.Request.Body.Position = 0;
            }
            var bearer = context.Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer ", StringComparison.Ordinal) ? h[7..] : null;
            var user = bearer is not null && State.AccessTokens.TryGetValue(bearer, out var u) ? u : null;
            var call = new FakeCall(context.Request.Method, path, context.Request.QueryString.Value ?? "", user?.Name, body);
            State.Calls.Enqueue(call);

            foreach (var (route, reply) in State.Overrides)
            {
                var full = $"{call.Method} {path}";
                if (route.EndsWith('*') ? !full.StartsWith(route[..^1], StringComparison.Ordinal) : full != route) continue;
                if (await reply(context, call) is { } result) { await result.ExecuteAsync(context); return; }
            }
            if (path.StartsWith("/trader/", StringComparison.Ordinal) || path.StartsWith("/marketdata/", StringComparison.Ordinal))
            {
                if (user is null) { await Error(401, "Client not authorized").ExecuteAsync(context); return; }
                context.Items["user"] = user;
                context.Items["body"] = body;
            }
            await next(context);
        });
        MapOAuth();
        MapTrader();
        MapMarketData();
    }

    private void MapOAuth()
    {
        _app.MapGet("/v1/oauth/authorize", (HttpRequest r) =>
        {
            var key = r.Query["client_id"].ToString();
            if (State.Users.All(u => u.AppKey != key)) return Results.Text("Unknown app", statusCode: 401);
            var self = _publicUrl + r.Path.Value + r.QueryString.Value;
            if (!r.Query.TryGetValue("login", out var login))
                return Results.Content("<h1>Fake Schwab</h1>" + string.Concat(State.Users.Select(u => $"<p><a href=\"{WebUtility.HtmlEncode(self)}&amp;login={u.Name}\">Sign in as {u.Name}</a></p>")), "text/html");
            var redirect = r.Query["redirect_uri"].ToString();
            // Real codes contain characters that need URL encoding.
            var code = Guid.NewGuid().ToString("N") + "@";
            State.Codes[code] = (State[login!], key, redirect);
            return Results.Redirect($"{redirect}?code={Uri.EscapeDataString(code)}&session=x&state={Uri.EscapeDataString(r.Query["state"].ToString())}");
        });
        _app.MapPost("/v1/oauth/token", async (HttpRequest r) =>
        {
            var form = await r.ReadFormAsync();
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(r.Headers.Authorization.ToString()[6..])).Split(':', 2);
            if (!State.Users.Any(u => u.AppKey == pair[0] && u.AppSecret == pair[1])) return Results.Json(new { error = "invalid_client", error_description = "Unauthorized " + pair[1] }, statusCode: 401);
            FakeUser user;
            string refresh;
            if (form["grant_type"] == "authorization_code")
            {
                if (!State.Codes.TryRemove(form["code"].ToString(), out var c) || c.AppKey != pair[0] || c.Redirect != form["redirect_uri"]) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                user = c.User;
                refresh = "refresh-" + Guid.NewGuid().ToString("N");
                State.RefreshTokens[refresh] = (user, pair[0]);
            }
            else
            {
                refresh = form["refresh_token"].ToString();
                if (!State.RefreshTokens.TryGetValue(refresh, out var t) || t.AppKey != pair[0]) return Results.Json(new { error = "refresh_token_authentication_error" }, statusCode: 400);
                user = t.User;
                Interlocked.Increment(ref State.RefreshCount);
            }
            var access = "access-" + Guid.NewGuid().ToString("N");
            State.AccessTokens[access] = user;
            return Results.Json(new { expires_in = State.AccessTokenSeconds, token_type = "Bearer", scope = "api", refresh_token = refresh, access_token = access, id_token = "x" });
        });
        _app.MapPost("/v1/oauth/revoke", async (HttpRequest r) =>
        {
            var form = await r.ReadFormAsync();
            State.RefreshTokens.TryRemove(form["token"].ToString(), out _);
            return Results.Ok();
        });
    }

    private static FakeUser User(HttpContext c) => (FakeUser)c.Items["user"]!;
    private static FakeAccount? Account(HttpContext c, string hash) => User(c).Accounts.SingleOrDefault(a => a.Hash == hash);

    private static JsonObject View(FakeAccount a, bool positions)
    {
        var held = a.Positions.Sum(p => (decimal)p["marketValue"]!);
        var account = new JsonObject
        {
            ["type"] = "MARGIN", ["accountNumber"] = a.Number, ["roundTrips"] = 0, ["isDayTrader"] = false, ["isClosingOnlyRestricted"] = false,
            ["initialBalances"] = new JsonObject { ["cashBalance"] = a.Cash, ["liquidationValue"] = a.Cash + held },
            ["currentBalances"] = new JsonObject { ["cashBalance"] = a.Cash, ["liquidationValue"] = a.Cash + held, ["equity"] = a.Cash + held, ["buyingPower"] = a.Cash * 2, ["longMarketValue"] = held, ["maintenanceRequirement"] = held * 0.3m },
            ["projectedBalances"] = new JsonObject { ["buyingPower"] = a.Cash * 2 },
        };
        if (positions && a.Positions.Count > 0) account["positions"] = new JsonArray([.. a.Positions.Select(p => p.DeepClone())]);
        return new JsonObject { ["securitiesAccount"] = account };
    }

    private void MapTrader()
    {
        var api = _app.MapGroup("/trader/v1");
        api.MapGet("/accounts/accountNumbers", (HttpContext c) => User(c).Accounts.Select(a => new { accountNumber = a.Number, hashValue = a.Hash }));
        api.MapGet("/accounts", (HttpContext c) => User(c).Accounts.Select(a => View(a, c.Request.Query["fields"] == "positions")));
        api.MapGet("/accounts/{hash}", (HttpContext c, string hash) => Account(c, hash) is { } a ? Results.Json(View(a, c.Request.Query["fields"] == "positions")) : Error(404, "Account not found"));
        api.MapGet("/userPreference", (HttpContext c) => Results.Json(new[]
        {
            new
            {
                accounts = User(c).Accounts.Select(a => new { accountNumber = a.Number, displayAcctId = a.Number[^3..] }),
                streamerInfo = new[] { new { streamerSocketUrl = Url.Replace("http", "ws") + "/ws", schwabClientCustomerId = User(c).CustomerId, schwabClientCorrelId = "corr-" + User(c).Name, schwabClientChannel = "N9", schwabClientFunctionId = "APIAPP" } },
            },
        }));
        api.MapGet("/accounts/{hash}/transactions", (HttpContext c, string hash) =>
            Account(c, hash) is { } a ? Results.Json(a.Transactions.Where(t => c.Request.Query["types"].ToString().Split(',').Contains((string)t["type"]!))) : Error(404, "Account not found"));

        api.MapGet("/accounts/{hash}/orders", (HttpContext c, string hash) => Account(c, hash) is { } a ? Results.Json(Filter(a.Orders, c)) : Error(404, "Account not found"));
        api.MapGet("/orders", (HttpContext c) => Results.Json(Filter(User(c).Accounts.SelectMany(a => a.Orders), c)));
        api.MapGet("/accounts/{hash}/orders/{id:long}", (HttpContext c, string hash, long id) =>
            Find(c, hash, id) is { } o ? Results.Json(o) : Error(404, "Order not found"));
        api.MapPost("/accounts/{hash}/orders", (HttpContext c, string hash) =>
        {
            if (Account(c, hash) is not { } a) return Error(404, "Account not found");
            var order = Accept(a, (JsonObject)c.Items["body"]!);
            c.Response.Headers.Location = $"{Url}/trader/v1/accounts/{hash}/orders/{order["orderId"]}";
            return Results.StatusCode(201);
        });
        api.MapPut("/accounts/{hash}/orders/{id:long}", (HttpContext c, string hash, long id) =>
        {
            if (Find(c, hash, id) is not { } old) return Error(404, "Order not found");
            if ((string)old["status"]! != "WORKING") return Error(400, "Order cannot be replaced");
            old["status"] = "REPLACED";
            old["cancelable"] = false;
            var order = Accept(Account(c, hash)!, (JsonObject)c.Items["body"]!);
            c.Response.Headers.Location = $"{Url}/trader/v1/accounts/{hash}/orders/{order["orderId"]}";
            return Results.StatusCode(201);
        });
        api.MapDelete("/accounts/{hash}/orders/{id:long}", (HttpContext c, string hash, long id) =>
        {
            if (Find(c, hash, id) is not { } o) return Error(404, "Order not found");
            if ((string)o["status"]! != "WORKING") return Error(400, "Order cannot be canceled");
            o["status"] = "CANCELED";
            o["cancelable"] = false;
            return Results.Ok();
        });
        api.MapPost("/accounts/{hash}/previewOrder", (HttpContext c, string hash) =>
        {
            if (Account(c, hash) is null) return Error(404, "Account not found");
            var body = (JsonObject)c.Items["body"]!;
            var result = new JsonObject
            {
                ["orderId"] = 0, ["orderValidationResult"] = new JsonObject { ["rejects"] = new JsonArray(), ["warns"] = new JsonArray() },
                ["commissionAndFee"] = new JsonObject
                {
                    ["commission"] = new JsonObject { ["commissionLegs"] = new JsonArray(new JsonObject { ["commissionValues"] = new JsonArray(new JsonObject { ["value"] = 0.65, ["type"] = "COMMISSION" }) }) },
                    ["fee"] = new JsonObject { ["feeLegs"] = new JsonArray(new JsonObject { ["feeValues"] = new JsonArray(new JsonObject { ["value"] = 0.02, ["type"] = "OPT_REG_FEE" }) }) },
                    ["trueCommission"] = new JsonObject { ["commissionLegs"] = new JsonArray() },
                },
            };
            // Groups of orders come back without an order summary.
            if ((string?)body["orderStrategyType"] != "OCO")
                result["orderStrategy"] = new JsonObject
                {
                    ["accountNumber"] = Account(c, hash)!.Number, ["orderType"] = body["orderType"]?.DeepClone(), ["price"] = body["price"] is { } p ? decimal.Parse(p.ToString(), System.Globalization.CultureInfo.InvariantCulture) : null, ["orderValue"] = 123.45,
                    ["orderBalance"] = new JsonObject { ["orderValue"] = 123.45, ["projectedAvailableFund"] = 1000, ["projectedBuyingPower"] = 2000, ["projectedCommission"] = 0.65 },
                };
            return Results.Json(result);
        });
    }

    private static IEnumerable<JsonNode> Filter(IEnumerable<JsonObject> orders, HttpContext c) => orders
        .Where(o => c.Request.Query["status"].ToString() is not { Length: > 0 } s || (string)o["status"]! == s).Select(o => o.DeepClone()).ToList();

    private static JsonObject? Find(HttpContext c, string hash, long id) => Account(c, hash)?.Orders.SingleOrDefault(o => (long)o["orderId"]! == id);

    private JsonObject Accept(FakeAccount a, JsonObject body)
    {
        var order = (JsonObject)body.DeepClone();
        order["orderId"] = State.NextOrderId();
        order["accountNumber"] = a.Number;
        order["enteredTime"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+0000", System.Globalization.CultureInfo.InvariantCulture);
        var filled = (string?)body["orderType"] == "MARKET";
        order["status"] = filled ? "FILLED" : "WORKING";
        order["cancelable"] = !filled;
        var quantity = (body["orderLegCollection"] as JsonArray)?.FirstOrDefault()?["quantity"]?.DeepClone() ?? 0;
        order["quantity"] = quantity.DeepClone();
        order["filledQuantity"] = filled ? quantity.DeepClone() : 0;
        order["remainingQuantity"] = filled ? 0 : quantity.DeepClone();
        lock (a.Orders) a.Orders.Add(order);
        return order;
    }

    private void MapMarketData()
    {
        var api = _app.MapGroup("/marketdata/v1");
        api.MapGet("/quotes", (HttpRequest r) => Results.Json(FakeMarket.Quotes(State, r.Query["symbols"].ToString().Split(','))));
        api.MapGet("/chains", (HttpRequest r) => FakeMarket.Chain(State, r.Query));
        api.MapGet("/expirationchain", (HttpRequest r) => Results.Json(FakeMarket.Expirations(State, r.Query["symbol"].ToString())));
        api.MapGet("/pricehistory", (HttpRequest r) => FakeMarket.History(State, r.Query));
        api.MapGet("/instruments", (HttpRequest r) => Results.Json(FakeMarket.Instruments(State, r.Query)));
        // Sorting is ignored, as on the real service.
        api.MapGet("/movers/{index}", (string index) => Results.Json(new
        {
            screeners = new[]
            {
                new { symbol = "F", description = "F INC", lastPrice = 10.0, netChange = -0.5, netPercentChange = -0.0476, volume = 900, totalVolume = 5000, trades = 10, marketShare = 18.0 },
                new { symbol = "TSLA", description = "TSLA INC", lastPrice = 250.0, netChange = 20.0, netPercentChange = 0.087, volume = 800, totalVolume = 5000, trades = 90, marketShare = 16.0 },
                new { symbol = "AAPL", description = "AAPL INC", lastPrice = 200.0, netChange = 4.0, netPercentChange = 0.0204, volume = 700, totalVolume = 5000, trades = 50, marketShare = 14.0 },
            },
        }));
        api.MapGet("/markets", (HttpRequest r) =>
        {
            var date = r.Query["date"].ToString() is { Length: > 0 } d ? d : FakeMarket.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var result = new JsonObject();
            foreach (var m in r.Query["markets"].ToString().Split(','))
                result[m] = new JsonObject
                {
                    [m == "equity" ? "EQ" : m] = new JsonObject
                    {
                        ["date"] = date, ["marketType"] = m.ToUpperInvariant(), ["product"] = m == "equity" ? "EQ" : m, ["productName"] = m, ["isOpen"] = true,
                        ["sessionHours"] = new JsonObject { ["regularMarket"] = new JsonArray(new JsonObject { ["start"] = date + "T09:30:00-05:00", ["end"] = date + "T16:00:00-05:00" }) },
                    },
                };
            return Results.Json(result);
        });
    }
}
