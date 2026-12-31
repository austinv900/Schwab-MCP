using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using SchwabMcp.FakeSchwab;
using SchwabMcp.Server.Storage;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class TokenTests
{
    private static async Task<HttpStatusCode> Ping(Harness h, string access)
    {
        using var http = h.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new("Bearer", access);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        using var r = await http.SendAsync(request, Ct);
        return r.StatusCode;
    }

    private static Task<(HttpStatusCode Status, System.Text.Json.Nodes.JsonNode Json)> Refresh(HttpClient http, string token) =>
        TokenAsync(http, ("grant_type", "refresh_token"), ("refresh_token", token));

    [Fact]
    public async Task An_expired_Schwab_token_is_renewed_once_for_many_calls_at_once()
    {
        await using var h = await StartAsync();
        h.State.AccessTokenSeconds = 1; // already within the renewal margin
        var client = await h.ConnectAsAsync();
        h.State.AccessTokenSeconds = 1800;
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.CallAsync("get_balances")));
        Assert.Equal(1, h.State.RefreshCount);
    }

    [Fact]
    public async Task A_token_that_Schwab_rejects_early_is_replaced()
    {
        await using var h = await StartAsync();
        var client = await h.ConnectAsAsync();
        h.State.AccessTokens.Clear();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => client.CallAsync("get_balances")));
        Assert.Equal(1, h.State.RefreshCount);
    }

    [Fact]
    public async Task A_login_that_Schwab_revoked_asks_the_user_to_sign_in()
    {
        await using var h = await StartAsync();
        var tokens = await h.SignInAsync();
        var client = await h.ConnectAsync(tokens.Access);
        h.State.AccessTokens.Clear();
        h.State.RefreshTokens.Clear();
        Assert.Contains("sign in again", await client.FailAsync("get_balances"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Ping(h, tokens.Access));
        // Signing in again repairs the client's existing access.
        await h.SignInAsync();
        Assert.Equal(HttpStatusCode.OK, await Ping(h, tokens.Access));
    }

    [Fact]
    public async Task Repeated_401s_stop_after_one_renewal()
    {
        await using var h = await StartAsync();
        var client = await h.ConnectAsAsync();
        h.State.On("GET /trader/v1/accounts/accountNumbers", 401);
        Assert.Contains("sign in again", await client.FailAsync("list_accounts"));
        Assert.Equal(1, h.State.RefreshCount);
    }

    [Fact]
    public async Task A_Schwab_outage_during_renewal_does_not_end_the_login()
    {
        await using var h = await StartAsync();
        var client = await h.ConnectAsAsync();
        h.State.AccessTokens.Clear();
        h.State.On("POST /v1/oauth/token", 503);
        Assert.Contains("Try again shortly", await client.FailAsync("get_balances"));
        h.State.Overrides.Clear();
        await client.CallAsync("get_balances");
    }

    [Fact]
    public async Task Access_ends_when_the_7_day_login_does()
    {
        await using var h = await StartAsync(fakeClock: true, settings: ("ACCESS_TOKEN_MINUTES", "1440"));
        var tokens = await h.SignInAsync();
        using var http = h.Browser();
        h.Clock!.Advance(TimeSpan.FromDays(6.9));
        var (status, json) = await Refresh(http, tokens.Refresh);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HttpStatusCode.OK, await Ping(h, (string)json["access_token"]!));

        h.Clock.Advance(TimeSpan.FromDays(0.2));
        Assert.Equal(HttpStatusCode.Unauthorized, await Ping(h, (string)json["access_token"]!));
        Assert.Equal("invalid_grant", (string)(await Refresh(http, (string)json["refresh_token"]!)).Json["error"]!);
    }

    [Fact]
    public async Task Access_tokens_expire()
    {
        await using var h = await StartAsync(fakeClock: true);
        var tokens = await h.SignInAsync();
        h.Clock!.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(HttpStatusCode.Unauthorized, await Ping(h, tokens.Access));
    }

    [Fact]
    public async Task Refresh_tokens_work_once_and_late_reuse_ends_that_client()
    {
        await using var h = await StartAsync(fakeClock: true);
        var tokens = await h.SignInAsync();
        using var http = h.Browser();
        var next = (string)(await Refresh(http, tokens.Refresh)).Json["refresh_token"]!;

        // A quick repeat is a client racing itself: refused, but harmless.
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(http, tokens.Refresh)).Status);
        Assert.Equal(HttpStatusCode.OK, await Ping(h, tokens.Access));

        h.Clock!.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(http, tokens.Refresh)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(http, next)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await Ping(h, tokens.Access));
    }

    [Theory]
    [InlineData("")]
    [InlineData("nonsense")]
    [InlineData("a.b")]
    public async Task Made_up_refresh_tokens_are_refused(string token)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        Assert.Equal("invalid_grant", (string)(await Refresh(http, token)).Json["error"]!);
    }

    [Fact]
    public async Task Sign_ins_survive_a_restart_but_not_a_different_encryption_key()
    {
        var folder = Directory.CreateTempSubdirectory("schwab-mcp-").FullName;
        try
        {
            await using var fake = await FakeSchwabServer.StartAsync();
            Tokens tokens;
            await using (var first = await StartAsync(folder: folder, fake: fake)) tokens = await first.SignInAsync();

            // Disposing the first harness stopped its fake, so the second gets a new one that knows the same login.
            await using var replacement = await FakeSchwabServer.StartAsync();
            foreach (var (k, v) in fake.State.AccessTokens) replacement.State.AccessTokens[k] = replacement.State[v.Name];
            await using (var second = await StartAsync(folder: folder, fake: replacement)) await (await second.ConnectAsync(tokens.Access)).CallAsync("list_accounts");

            await using var third = await StartAsync(folder: folder, settings: ("TOKEN_ENCRYPTION_KEY", Convert.ToBase64String(new byte[32])));
            Assert.Equal(HttpStatusCode.Unauthorized, await Ping(third, tokens.Access));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Nothing_readable_is_stored_on_disk()
    {
        await using var h = await StartAsync();
        var tokens = await h.SignInAsync();
        await (await h.ConnectAsync(tokens.Access)).CallAsync("get_positions");
        var bytes = "";
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(h.DatabasePath)!))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, Ct);
            bytes += Encoding.Latin1.GetString(copy.ToArray());
        }
        Assert.NotEmpty(bytes);
        foreach (var secret in (string[])["app-alice", "secret-alice", "CUST-ALICE", tokens.Access, tokens.Refresh, tokens.Refresh.Split('.')[1], .. h.State.AccessTokens.Keys, .. h.State.RefreshTokens.Keys])
            Assert.DoesNotContain(secret, bytes);
    }

    [Fact]
    public async Task Disconnect_ends_every_client_of_that_user_only()
    {
        await using var h = await StartAsync();
        var (a1, a2, b) = (await h.SignInAsync(), await h.SignInAsync(), await h.SignInAsync("bob"));
        await (await h.ConnectAsync(a1.Access)).CallAsync("disconnect");
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.OK), (await Ping(h, a1.Access), await Ping(h, a2.Access), await Ping(h, b.Access)));

        // A later sign-in must not bring the old clients back.
        await h.SignInAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, await Ping(h, a2.Access));
    }

    [Fact]
    public async Task Disconnect_still_works_when_Schwab_does_not_answer()
    {
        await using var h = await StartAsync();
        var client = await h.ConnectAsAsync();
        h.State.On("POST /v1/oauth/revoke", (c, _) => { c.Abort(); return Task.FromResult<IResult?>(Results.Empty); });
        Assert.Contains("did not confirm", (string)(await client.CallAsync("disconnect"))["warning"]!);
    }

    [Fact]
    public async Task Users_are_recognised_by_Schwab_customer_and_never_mixed_up()
    {
        await using var h = await StartAsync();
        var alice = await h.ConnectAsAsync("alice");
        var bob = await h.ConnectAsAsync("bob");
        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i => (Alice: i % 2 == 0, Text: (await (i % 2 == 0 ? alice : bob).CallAsync("list_accounts")).ToJsonString())));
        Assert.All(results, r => Assert.Contains(r.Alice ? "HASHALICE1" : "HASHBOB1", r.Text));
        Assert.All(results, r => Assert.DoesNotContain(r.Alice ? "BOB" : "ALICE", r.Text));
        Assert.Contains("No account matches", await bob.FailAsync("get_positions", new { account = "HASHALICE1" }));
        Assert.DoesNotContain(h.State.Calls, c => c.User == "bob" && c.Path.Contains("ALICE"));
    }
}
