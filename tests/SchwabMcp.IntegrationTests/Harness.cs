using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SchwabMcp.FakeSchwab;

namespace SchwabMcp.IntegrationTests;

public sealed record Tokens(string Access, string Refresh, string Scope, string ClientId);

/// <summary>The real server, talking over the network to the fake Schwab.</summary>
public sealed class Harness : IAsyncDisposable
{
    public const string Redirect = "http://127.0.0.1:5000/callback";
    public static readonly string Key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<McpClient> _clients = [];
    private readonly string _folder;
    private readonly bool _ownsFolder;
    public FakeSchwabServer Fake { get; private init; } = null!;
    public FakeState State => Fake.State;
    public WebApplicationFactory<Program> App { get; private init; } = null!;
    public LogSink Logs { get; } = new();
    public FakeTimeProvider? Clock { get; private init; }
    public string DatabasePath => Path.Combine(_folder, "test.db");

    private Harness(string? folder)
    {
        _ownsFolder = folder is null;
        _folder = folder ?? Directory.CreateTempSubdirectory("schwab-mcp-").FullName;
    }

    public static async Task<Harness> StartAsync(bool fakeClock = false, string? folder = null, FakeSchwabServer? fake = null, Action<IServiceCollection>? services = null, params (string Name, string Value)[] settings)
    {
        fake ??= await FakeSchwabServer.StartAsync();
        var clock = fakeClock ? new FakeTimeProvider(DateTimeOffset.UtcNow) : null;
        Harness h = null!;
        h = new Harness(folder)
        {
            Fake = fake,
            Clock = clock,
            App = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseSetting("SCHWAB_API_URL", fake.Url);
                b.UseSetting("TOKEN_ENCRYPTION_KEY", Key);
                b.UseSetting("DATABASE_PATH", h.DatabasePath);
                b.UseSetting("PUBLIC_BASE_URL", "http://localhost");
                b.UseSetting("REQUESTS_PER_MINUTE", "100000");
                b.UseSetting("LOGIN_ATTEMPTS_PER_MINUTE", "1000");
                b.UseSetting("MAX_ORDER_COST_USD", "10000");
                foreach (var (k, v) in settings) b.UseSetting(k, v);
                b.ConfigureTestServices(s =>
                {
                    s.AddLogging(l => l.ClearProviders().AddProvider(h.Logs).SetMinimumLevel(LogLevel.Trace).AddFilter<LogSink>(null, LogLevel.Trace));
                    if (clock is not null) s.AddSingleton<TimeProvider>(clock);
                    services?.Invoke(s);
                });
            }),
        };
        return h;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var c in _clients) await c.DisposeAsync();
        await App.DisposeAsync();
        await Fake.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (_ownsFolder) Directory.Delete(_folder, true);
    }

    /// <summary>Plays the part of a browser: keeps cookies, but shows each redirect to the test.</summary>
    public HttpClient Browser() => App.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = true });
    /// <summary>Waits for something that happens in the background.</summary>
    public static async Task EventuallyAsync(Func<bool> done, string what)
    {
        for (var i = 0; i < 400; i++)
        {
            if (done()) return;
            await Task.Delay(25, Ct);
        }
        Assert.Fail("Never happened: " + what);
    }

    /// <summary>The id this server gives a user.</summary>
    public string IdOf(string user) => Service<SchwabMcp.Server.Auth.Sealer>().Fingerprint(State[user].CustomerId, "user");

    public T Service<T>() where T : notnull => App.Services.GetRequiredService<T>();

    // ---------- Sign-in, one step at a time ----------

    public static async Task<string> RegisterAsync(HttpClient http, string redirect = Redirect, string name = "Test client")
    {
        using var r = await http.PostAsync("/oauth/register", new StringContent(JsonSerializer.Serialize(new { client_name = name, redirect_uris = new[] { redirect } }), Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (string)JsonNode.Parse(await r.Content.ReadAsStringAsync(Ct))!["client_id"]!;
    }

    public static string Challenge(string verifier) => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    public static string NewVerifier() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string AuthorizeUrl(string clientId, string verifier, string redirect = Redirect, params (string, string?)[] changes)
    {
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = redirect, ["code_challenge"] = Challenge(verifier), ["code_challenge_method"] = "S256", ["state"] = "client-state",
        };
        foreach (var (k, v) in changes) query[k] = v;
        return QueryHelpers.AddQueryString("/oauth/authorize", query.Where(q => q.Value is not null));
    }

    public static string Hidden(string html, string name) => WebUtility.HtmlDecode(Regex.Match(html, $"name=\"{name}\" value=\"([^\"]*)\"").Groups[1].Value);

    public static async Task<HttpResponseMessage> SubmitAsync(HttpClient browser, string authorizeUrl, string user, bool trade, params (string, string)[] extra)
    {
        var html = await browser.GetStringAsync(authorizeUrl, Ct);
        var form = new Dictionary<string, string>
        {
            ["request"] = Hidden(html, "request"), ["app_key"] = "app-" + user, ["app_secret"] = "secret-" + user, ["callback"] = "server", ["access"] = trade ? "trade" : "read",
        };
        foreach (var (k, v) in extra) form[k] = v;
        return await browser.PostAsync("/oauth/authorize", new FormUrlEncodedContent(form), Ct);
    }

    /// <summary>Signs in on Schwab's page and returns the address Schwab sends the browser back to.</summary>
    public static async Task<string> AtSchwabAsync(string schwabUrl, string user)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var r = await http.GetAsync(schwabUrl + "&login=" + user, Ct);
        return r.Headers.Location!.OriginalString;
    }

    public static async Task<(HttpStatusCode Status, JsonNode Json)> TokenAsync(HttpClient http, params (string, string)[] form)
    {
        using var r = await http.PostAsync("/oauth/token", new FormUrlEncodedContent(form.ToDictionary(f => f.Item1, f => f.Item2)), Ct);
        return (r.StatusCode, JsonNode.Parse(await r.Content.ReadAsStringAsync(Ct))!);
    }

    public static string Param(string url, string name) => QueryHelpers.ParseQuery(new Uri(url).Query)[name].ToString();

    public async Task<Tokens> SignInAsync(string user = "alice", bool trade = true, params (string, string)[] extra)
    {
        using var browser = Browser();
        var client = await RegisterAsync(browser);
        var verifier = NewVerifier();
        using var toSchwab = await SubmitAsync(browser, AuthorizeUrl(client, verifier), user, trade, extra);
        Assert.Equal(HttpStatusCode.Redirect, toSchwab.StatusCode);
        using var back = await browser.GetAsync(await AtSchwabAsync(toSchwab.Headers.Location!.OriginalString, user), Ct);
        Assert.True(back.StatusCode == HttpStatusCode.Redirect, await back.Content.ReadAsStringAsync(Ct));
        var (status, json) = await TokenAsync(browser, ("grant_type", "authorization_code"), ("code", Param(back.Headers.Location!.OriginalString, "code")),
            ("client_id", client), ("redirect_uri", Redirect), ("code_verifier", verifier));
        Assert.Equal(HttpStatusCode.OK, status);
        return new Tokens((string)json["access_token"]!, (string)json["refresh_token"]!, (string)json["scope"]!, client);
    }

    // ---------- Tools ----------

    public async Task<McpClient> ConnectAsync(string accessToken)
    {
        var client = await McpClient.CreateAsync(new HttpClientTransport(new()
        {
            Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + accessToken },
        }, App.CreateClient(), ownsHttpClient: true), cancellationToken: Ct);
        lock (_clients) _clients.Add(client);
        return client;
    }

    public async Task<McpClient> ConnectAsAsync(string user = "alice", bool trade = true, params (string, string)[] extra) => await ConnectAsync((await SignInAsync(user, trade, extra)).Access);
}

public static class ClientExtensions
{
    public static async Task<(bool Ok, string Text)> TryCallAsync(this McpClient client, string tool, object? args = null)
    {
        var map = args is null ? [] : JsonSerializer.SerializeToNode(args)!.AsObject().ToDictionary(p => p.Key, p => (object?)p.Value);
        var result = await client.CallToolAsync(tool, map, cancellationToken: Harness.Ct);
        return (result.IsError is not true, string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
    }

    public static async Task<JsonNode> CallAsync(this McpClient client, string tool, object? args = null)
    {
        var (ok, text) = await client.TryCallAsync(tool, args);
        Assert.True(ok, $"{tool} failed: {text}");
        return JsonNode.Parse(text)!;
    }

    public static async Task<string> FailAsync(this McpClient client, string tool, object? args = null)
    {
        var (ok, text) = await client.TryCallAsync(tool, args);
        Assert.False(ok, $"{tool} should have failed but returned: {text}");
        return text;
    }
}

public sealed class LogSink : ILoggerProvider, ILogger
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
    public string All => string.Join('\n', _lines);
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter) => _lines.Enqueue($"{level} {formatter(state, ex)} {ex}");
    public void Dispose() { }
}
