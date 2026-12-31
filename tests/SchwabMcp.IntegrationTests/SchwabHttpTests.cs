using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using SchwabMcp.FakeSchwab;
using SchwabMcp.Server.Api;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class SchwabHttpTests
{
    private const string Read = "/trader/v1/accounts/HASHALICE1", Orders = "/trader/v1/accounts/HASHALICE1/orders";

    /// <summary>Signs alice in and returns a way to send requests as that user.</summary>
    private static async Task<Func<HttpMethod, string, JsonNode?, Task<SchwabResponse>>> SenderAsync(Harness h)
    {
        await h.SignInAsync();
        var id = h.Service<Server.Storage.Database>().Single("SELECT user_id FROM connections", r => r.GetString(0))!;
        var http = h.Service<SchwabHttp>();
        return (method, path, body) => http.SendAsync(id, method, path, null, body, Ct);
    }

    private static FakeOverride Fail(int times, int status, string body = "{}") => (_, _) =>
        Task.FromResult(Interlocked.Decrement(ref times) >= 0 ? Results.Content(body, "application/json", statusCode: status) : null);

    [Theory]
    [InlineData(429)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task Reads_are_retried_when_Schwab_is_busy(int status)
    {
        await using var h = await StartAsync();
        var send = await SenderAsync(h);
        h.State.On("GET " + Read, Fail(1, status));
        Assert.NotNull((await send(HttpMethod.Get, Read, null)).Json["securitiesAccount"]);
        Assert.Equal(2, h.State.CallsTo("GET", Read).Count());
    }

    [Fact]
    public async Task Reads_give_up_after_three_tries()
    {
        await using var h = await StartAsync();
        var send = await SenderAsync(h);
        h.State.On("GET " + Read, 503);
        var ex = await Assert.ThrowsAsync<SchwabApiException>(() => send(HttpMethod.Get, Read, null));
        Assert.False(ex.OutcomeUnknown);
        Assert.Equal(3, h.State.CallsTo("GET", Read).Count());
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(429, false)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    public async Task Writes_are_sent_once(int status, bool unknown)
    {
        await using var h = await StartAsync();
        var send = await SenderAsync(h);
        h.State.On("POST " + Orders, status);
        var ex = await Assert.ThrowsAsync<SchwabApiException>(() => send(HttpMethod.Post, Orders, new JsonObject()));
        Assert.Equal(unknown, ex.OutcomeUnknown);
        Assert.Single(h.State.CallsTo("POST", Orders));
    }

    [Fact]
    public async Task A_dropped_connection_during_a_write_is_an_unknown_outcome()
    {
        await using var h = await StartAsync();
        var send = await SenderAsync(h);
        h.State.On("POST " + Orders, (c, _) => { c.Abort(); return Task.FromResult<IResult?>(Results.Empty); });
        Assert.True((await Assert.ThrowsAsync<SchwabApiException>(() => send(HttpMethod.Post, Orders, new JsonObject()))).OutcomeUnknown);
        Assert.Single(h.State.CallsTo("POST", Orders));
    }

    [Theory]
    [InlineData("""{"message":"Bad thing"}""", "Bad thing")]
    [InlineData("""{"message":"Bad","errors":["One","Two"]}""", "Bad; One; Two")]
    [InlineData("""{"errors":[{"title":"T","detail":"D"},{"title":"Only title"}]}""", "D; Only title")]
    [InlineData("<html>oops</html>", "no details given")]
    [InlineData("", "no details given")]
    public async Task Error_messages_are_read_from_every_shape_Schwab_uses(string body, string expected)
    {
        await using var h = await StartAsync();
        var send = await SenderAsync(h);
        h.State.On("GET " + Read, 400, body);
        Assert.EndsWith(": " + expected, (await Assert.ThrowsAsync<SchwabApiException>(() => send(HttpMethod.Get, Read, null))).Message);
    }

    [Fact]
    public async Task Long_errors_are_cut_and_non_json_is_reported()
    {
        await using var h = await StartAsync();
        var send = await SenderAsync(h);
        h.State.On("GET " + Read, 400, new JsonObject { ["message"] = new string('x', 5000) }.ToJsonString());
        Assert.InRange((await Assert.ThrowsAsync<SchwabApiException>(() => send(HttpMethod.Get, Read, null))).Message.Length, 400, 500);
        h.State.On("GET " + Read, 200, "<html>");
        Assert.Contains("not JSON", (await Assert.ThrowsAsync<SchwabApiException>(() => send(HttpMethod.Get, Read, null))).Message);
    }

    [Fact]
    public async Task Requests_beyond_the_limit_wait()
    {
        await using var h = await StartAsync(settings: ("REQUESTS_PER_MINUTE", "120"));
        var send = await SenderAsync(h);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        // 60 can go at once, then one a second.
        await Task.WhenAll(Enumerable.Range(0, 62).Select(_ => send(HttpMethod.Get, Read, null)));
        Assert.True(watch.Elapsed > TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task No_secret_reaches_the_logs()
    {
        await using var h = await StartAsync();
        var tokens = await h.SignInAsync();
        var client = await h.ConnectAsync(tokens.Access);
        await client.CallAsync("get_balances");
        h.State.On("GET " + Read, 400, """{"message":"no"}""");
        await client.FailAsync("get_balances");
        h.State.AccessTokens.Clear();
        h.State.RefreshTokens.Clear();
        await client.FailAsync("get_positions");
        Assert.NotEmpty(h.Logs.All);
        foreach (var secret in (string[])["secret-alice", tokens.Access, tokens.Refresh, "11112345", "access-", "refresh-"]) Assert.DoesNotContain(secret, h.Logs.All);
    }
}
