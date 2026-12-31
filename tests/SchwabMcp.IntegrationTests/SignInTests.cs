using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using static SchwabMcp.IntegrationTests.Harness;

namespace SchwabMcp.IntegrationTests;

public sealed class SignInTests
{
    [Fact]
    public async Task Full_sign_in_gives_access_to_the_tools()
    {
        await using var h = await StartAsync();
        var tokens = await h.SignInAsync();
        Assert.Equal("schwab:read schwab:trade", tokens.Scope);
        var accounts = await (await h.ConnectAsync(tokens.Access)).CallAsync("list_accounts");
        Assert.Equal("****2345", (string)accounts["accounts"]![0]!["number"]!);
    }

    [Fact]
    public async Task Calls_without_a_token_are_pointed_at_the_sign_in_metadata()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await http.PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("Bearer resource_metadata=\"http://localhost/.well-known/oauth-protected-resource/mcp\"", r.Headers.WwwAuthenticate.ToString());

        var resource = JsonNode.Parse(await http.GetStringAsync("/.well-known/oauth-protected-resource/mcp", Ct))!;
        Assert.Equal("http://localhost/mcp", (string)resource["resource"]!);
        var server = JsonNode.Parse(await http.GetStringAsync("/.well-known/oauth-authorization-server", Ct))!;
        Assert.Equal("http://localhost/oauth/register", (string)server["registration_endpoint"]!);
        Assert.Equal("S256", (string)server["code_challenge_methods_supported"]![0]!);
    }

    [Fact]
    public async Task Made_up_tokens_are_refused()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nonsense");
        using var r = await http.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("invalid_token", r.Headers.WwwAuthenticate.ToString());
    }

    [Theory]
    [InlineData("https://evil.example/callback")]
    [InlineData("http://claude.ai/callback")]
    [InlineData("https://claude.ai.evil.example/x")]
    [InlineData("https://user@claude.ai/x")]
    [InlineData("https://claude.ai:8443/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://claude.ai/x#fragment")]
    public async Task Clients_cannot_register_unknown_return_addresses(string redirect)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await http.PostAsync("/oauth/register", new StringContent(new JsonObject { ["redirect_uris"] = new JsonArray(redirect) }.ToJsonString(), Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("invalid_redirect_uri", await r.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task Broken_registrations_are_refused(string body)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await http.PostAsync("/oauth/register", new StringContent(body, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task The_sign_in_page_never_redirects_to_an_unregistered_address()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        var client = await RegisterAsync(http);
        foreach (var url in new[]
        {
            AuthorizeUrl("made-up", NewVerifier()),
            AuthorizeUrl(client, NewVerifier(), "https://claude.ai/other"),
            AuthorizeUrl(client, NewVerifier(), "http://127.0.0.1:5000/other"),
        })
        {
            using var r = await http.GetAsync(url, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Null(r.Headers.Location);
        }
        // Apps on the same computer pick a new port each time.
        using var other = await http.GetAsync(AuthorizeUrl(client, NewVerifier(), "http://127.0.0.1:6111/callback"), Ct);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Theory]
    [InlineData("response_type", "token", "unsupported_response_type")]
    [InlineData("code_challenge_method", "plain", "invalid_request")]
    [InlineData("code_challenge", null, "invalid_request")]
    [InlineData("scope", "everything", "invalid_scope")]
    [InlineData("resource", "https://other.example/mcp", "invalid_target")]
    public async Task Bad_authorization_requests_return_an_error_to_the_client(string name, string? value, string error)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await http.GetAsync(AuthorizeUrl(await RegisterAsync(http), NewVerifier(), changes: (name, value)), Ct);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var url = r.Headers.Location!.OriginalString;
        Assert.StartsWith(Redirect, url);
        Assert.Equal((error, "client-state"), (Param(url, "error"), Param(url, "state")));
    }

    [Fact]
    public async Task The_page_escapes_names_and_cannot_be_framed()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await http.GetAsync(AuthorizeUrl(await RegisterAsync(http, name: "<script>alert(1)</script>"), NewVerifier()), Ct);
        var html = await r.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("<script", html);
        Assert.Contains("frame-ancestors 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.True(r.Headers.CacheControl!.NoStore);
    }

    [Theory]
    [InlineData("app_key", "", "Enter both")]
    [InlineData("app_secret", "", "Enter both")]
    [InlineData("max_order_cost", "lots", "limit per order")]
    [InlineData("max_order_cost", "0", "limit per order")]
    [InlineData("max_order_cost", "-5", "limit per order")]
    public async Task Form_mistakes_show_the_form_again(string field, string value, string message)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "alice", true, (field, value));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains(message, await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Only_allowed_app_keys_can_sign_in()
    {
        await using var h = await StartAsync(settings: ("ALLOWED_APP_KEYS", "app-alice"));
        await h.SignInAsync("alice");
        using var http = h.Browser();
        using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "bob", true);
        Assert.Contains("allowed list", await r.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain(h.State.Calls, c => c.Query.Contains("app-bob"));
    }

    [Fact]
    public async Task A_wrong_app_secret_is_explained()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "alice", true, ("app_secret", "wrong-secret-value"));
        using var back = await http.GetAsync(await AtSchwabAsync(r.Headers.Location!.OriginalString, "alice"), Ct);
        var html = await back.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
        Assert.Contains("app secret", html);
        Assert.DoesNotContain("wrong-secret-value", html);
    }

    [Fact]
    public async Task A_sign_in_cannot_be_finished_in_another_browser()
    {
        await using var h = await StartAsync();
        using var attacker = h.Browser();
        using var victim = h.Browser();
        using var r = await SubmitAsync(attacker, AuthorizeUrl(await RegisterAsync(attacker), NewVerifier()), "alice", true);
        // The attacker sends the Schwab link to someone else, who signs in with their own account.
        var callback = await AtSchwabAsync(r.Headers.Location!.OriginalString, "bob");
        using var response = await victim.GetAsync(callback, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("another browser", await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(h.State.AccessTokens);
    }

    [Fact]
    public async Task A_callback_works_once()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "alice", true);
        var callback = await AtSchwabAsync(r.Headers.Location!.OriginalString, "alice");
        using var first = await http.GetAsync(callback, Ct);
        using var second = await http.GetAsync(callback, Ct);
        Assert.Equal((HttpStatusCode.Redirect, HttpStatusCode.BadRequest), (first.StatusCode, second.StatusCode));
    }

    [Fact]
    public async Task Refusing_at_Schwab_returns_access_denied()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "alice", true);
        using var back = await http.GetAsync("/schwab/callback?state=" + Param(r.Headers.Location!.OriginalString, "state"), Ct);
        Assert.Equal("access_denied", Param(back.Headers.Location!.OriginalString, "error"));
    }

    [Fact]
    public async Task An_abandoned_sign_in_expires()
    {
        await using var h = await StartAsync(fakeClock: true);
        using var http = h.Browser();
        using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "alice", true);
        var callback = await AtSchwabAsync(r.Headers.Location!.OriginalString, "alice");
        h.Clock!.Advance(TimeSpan.FromMinutes(16));
        using var back = await http.GetAsync(callback, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
    }

    [Fact]
    public async Task The_address_can_be_pasted_when_the_app_uses_a_local_callback()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        var client = await RegisterAsync(http);
        var verifier = NewVerifier();
        using var page = await SubmitAsync(http, AuthorizeUrl(client, verifier), "alice", true, ("callback", "local"), ("local_callback", "https://127.0.0.1:8182/"));
        var html = await page.Content.ReadAsStringAsync(Ct);
        var schwabUrl = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(html, "href=\"([^\"]*authorize[^\"]*)\"").Groups[1].Value);
        var pasted = await AtSchwabAsync(schwabUrl, "alice");
        Assert.StartsWith("https://127.0.0.1:8182/?code=", pasted);
        var pending = Hidden(html, "pending");

        Task<HttpResponseMessage> Paste(HttpClient from, string url) => from.PostAsync("/oauth/paste", new FormUrlEncodedContent(new Dictionary<string, string> { ["pending"] = pending, ["url"] = url }), Ct);
        using var wrong = await Paste(http, "https://127.0.0.1:8182/?code=x&state=other");
        Assert.Contains("Copy the whole address", await wrong.Content.ReadAsStringAsync(Ct));
        using var stranger = h.Browser();
        using var elsewhere = await Paste(stranger, pasted);
        Assert.Equal(HttpStatusCode.BadRequest, elsewhere.StatusCode);

        using var done = await Paste(http, " " + pasted + " ");
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        var (status, _) = await TokenAsync(http, ("grant_type", "authorization_code"), ("code", Param(done.Headers.Location!.OriginalString, "code")), ("client_id", client), ("redirect_uri", Redirect), ("code_verifier", verifier));
        Assert.Equal(HttpStatusCode.OK, status);
        using var again = await Paste(http, pasted);
        Assert.Contains("expired", await again.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("http://127.0.0.1")]
    [InlineData("https://evil.example")]
    [InlineData("https://127.0.0.1@evil.example")]
    [InlineData("")]
    public async Task Pasting_only_supports_https_on_this_computer(string callback)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "alice", true, ("callback", "local"), ("local_callback", callback));
        Assert.Contains("must start with https://127.0.0.1", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Codes_need_the_right_client_address_and_verifier_and_work_once()
    {
        await using var h = await StartAsync();
        foreach (var wrong in new[] { "client_id", "redirect_uri", "code_verifier", "none" })
        {
            using var http = h.Browser();
            var client = await RegisterAsync(http);
            var verifier = NewVerifier();
            using var r = await SubmitAsync(http, AuthorizeUrl(client, verifier), "alice", true);
            using var back = await http.GetAsync(await AtSchwabAsync(r.Headers.Location!.OriginalString, "alice"), Ct);
            (string, string)[] form = [("grant_type", "authorization_code"), ("code", Param(back.Headers.Location!.OriginalString, "code")), ("client_id", client), ("redirect_uri", Redirect), ("code_verifier", verifier)];
            var (status, _) = await TokenAsync(http, [.. form.Select(f => f.Item1 == wrong ? (f.Item1, NewVerifier()) : f)]);
            Assert.Equal(wrong == "none" ? HttpStatusCode.OK : HttpStatusCode.BadRequest, status);
            // Whether or not it worked, the code is now spent.
            Assert.Equal("invalid_grant", (string)(await TokenAsync(http, form)).Json["error"]!);
        }
    }

    [Fact]
    public async Task Unsupported_grants_are_refused()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        Assert.Equal("unsupported_grant_type", (string)(await TokenAsync(http, ("grant_type", "password"))).Json["error"]!);
        using var r = await http.PostAsync("/oauth/token", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
        Assert.Contains("invalid_request", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Sign_in_attempts_are_limited()
    {
        await using var h = await StartAsync(settings: ("LOGIN_ATTEMPTS_PER_MINUTE", "2"));
        using var http = h.Browser();
        var url = AuthorizeUrl(await RegisterAsync(http), NewVerifier());
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++) { using var r = await SubmitAsync(http, url, "alice", true); codes.Add(r.StatusCode); }
        Assert.Equal([HttpStatusCode.Redirect, HttpStatusCode.Redirect, HttpStatusCode.TooManyRequests], codes);
    }

    [Fact]
    public async Task Schwab_problems_during_sign_in_are_explained()
    {
        await using var h = await StartAsync();
        async Task<string> Try()
        {
            using var http = h.Browser();
            using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "alice", true);
            using var back = await http.GetAsync(await AtSchwabAsync(r.Headers.Location!.OriginalString, "alice"), Ct);
            Assert.Equal(HttpStatusCode.BadGateway, back.StatusCode);
            return await back.Content.ReadAsStringAsync(Ct);
        }
        h.State.On("GET /trader/v1/userPreference", 500);
        Assert.Contains("which customer", await Try());
        h.State.On("GET /trader/v1/userPreference", 200, "{}");
        Assert.Contains("which customer", await Try());
        h.State.On("POST /v1/oauth/token", 503);
        Assert.Contains("could not complete", await Try());
        h.State.On("POST /v1/oauth/token", 200, "<html>");
        Assert.Contains("could not complete", await Try());
    }

    [Fact]
    public async Task Read_only_is_the_default_choice_and_a_client_can_ask_for_it()
    {
        await using var h = await StartAsync();
        Assert.Equal("schwab:read", (await h.SignInAsync(trade: false)).Scope);

        // The form can't grant more than the client asked for.
        using var http = h.Browser();
        var client = await RegisterAsync(http);
        var verifier = NewVerifier();
        using var r = await SubmitAsync(http, AuthorizeUrl(client, verifier, changes: ("scope", "schwab:read")), "alice", trade: true);
        using var back = await http.GetAsync(await AtSchwabAsync(r.Headers.Location!.OriginalString, "alice"), Ct);
        var (_, json) = await TokenAsync(http, ("grant_type", "authorization_code"), ("code", Param(back.Headers.Location!.OriginalString, "code")), ("client_id", client), ("redirect_uri", Redirect), ("code_verifier", verifier));
        Assert.Equal("schwab:read", (string)json["scope"]!);
    }

    [Theory]
    [InlineData("READ_ONLY", "true")]
    [InlineData("MAX_ORDER_COST_USD", "")]
    public async Task Trading_is_not_offered_unless_the_server_allows_it(string name, string value)
    {
        await using var h = await StartAsync(settings: (name, value));
        Assert.Equal("schwab:read", (await h.SignInAsync(trade: true)).Scope);
        using var http = h.Browser();
        Assert.DoesNotContain("value=\"trade\"", await http.GetStringAsync(AuthorizeUrl(await RegisterAsync(http), NewVerifier()), Ct));
    }

    [Theory]
    [InlineData("https://claude.ai/api/callback", "claude.ai")]
    [InlineData("cursor://anysphere.cursor-mcp/oauth/callback", "the cursor app")]
    [InlineData("http://localhost:1234/x", "an app on this computer")]
    public async Task The_page_says_where_access_goes(string redirect, string expected)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        Assert.Contains(expected, await http.GetStringAsync(AuthorizeUrl(await RegisterAsync(http, redirect), NewVerifier(), redirect), Ct));
    }

    [Theory]
    [InlineData("""{"redirect_uris":[null]}""")]
    [InlineData("""{"redirect_uris":"http://localhost/"}""")]
    [InlineData("null")]
    public async Task Odd_registrations_are_refused(string body)
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        using var r = await http.PostAsync("/oauth/register", new StringContent(body, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        using var unnamed = await http.PostAsync("/oauth/register", new StringContent("""{"redirect_uris":["http://localhost/?a=1"]}""", Encoding.UTF8, "application/json"), Ct);
        Assert.Contains("An MCP client", await unnamed.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Requests_with_missing_or_repeated_values_are_refused()
    {
        await using var h = await StartAsync();
        using var http = h.Browser();
        var client = await RegisterAsync(http);
        var good = AuthorizeUrl(client, NewVerifier());
        foreach (var bad in new[] { "/oauth/authorize", AuthorizeUrl(client, NewVerifier(), changes: ("redirect_uri", null)), good + "&client_id=x", good + "&redirect_uri=https://evil.example" })
        {
            using var r = await http.GetAsync(bad, Ct);
            Assert.Equal((HttpStatusCode.BadRequest, null), (r.StatusCode, r.Headers.Location));
        }
        foreach (var resource in new[] { "http://localhost", "http://localhost/mcp", "http://localhost/mcp/" })
        {
            using var r = await http.GetAsync(AuthorizeUrl(client, NewVerifier(), changes: ("resource", resource)), Ct);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        foreach (var path in new[] { "/oauth/authorize", "/oauth/paste" })
        {
            using var r = await http.PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
            Assert.Contains("expired", await r.Content.ReadAsStringAsync(Ct));
        }
        Assert.Equal("invalid_grant", (string)(await TokenAsync(http, ("grant_type", "authorization_code"))).Json["error"]!);
    }

    [Fact]
    public async Task A_code_without_a_verifier_is_refused()
    {
        await using var h = await StartAsync();
        foreach (var verifier in new string?[] { null, "short", new('x', 129) })
        {
            using var http = h.Browser();
            var client = await RegisterAsync(http);
            using var r = await SubmitAsync(http, AuthorizeUrl(client, NewVerifier()), "alice", false);
            using var back = await http.GetAsync(await AtSchwabAsync(r.Headers.Location!.OriginalString, "alice"), Ct);
            List<(string, string)> form = [("grant_type", "authorization_code"), ("code", Param(back.Headers.Location!.OriginalString, "code")), ("client_id", client), ("redirect_uri", Redirect)];
            if (verifier is not null) form.Add(("code_verifier", verifier));
            Assert.Equal("invalid_grant", (string)(await TokenAsync(http, [.. form])).Json["error"]!);
        }
    }

    [Fact]
    public async Task Refreshing_is_limited_too()
    {
        await using var h = await StartAsync(settings: ("LOGIN_ATTEMPTS_PER_MINUTE", "1"));
        using var http = h.Browser();
        Assert.Equal("invalid_grant", (string)(await TokenAsync(http, ("grant_type", "refresh_token"))).Json["error"]!);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await TokenAsync(http, ("grant_type", "refresh_token"))).Status);
    }

    [Theory]
    [InlineData("/v1/oauth/token", "timeout", "Could not reach Schwab")]
    [InlineData("/v1/oauth/token", "broken", "Could not reach Schwab")]
    [InlineData("/v1/oauth/token", "refused", "Could not reach Schwab")]
    [InlineData("/trader/v1/userPreference", "timeout", "which customer")]
    [InlineData("/trader/v1/userPreference", "broken", "which customer")]
    [InlineData("/trader/v1/userPreference", "refused", "which customer")]
    public async Task Connection_trouble_during_sign_in_is_explained(string path, string trouble, string expected)
    {
        await using var h = await StartAsync(services: s => s.AddHttpClient(SchwabMcp.Server.Auth.SchwabLogin.ClientName).AddHttpMessageHandler(() => new Trouble(path, trouble)));
        using var http = h.Browser();
        using var r = await SubmitAsync(http, AuthorizeUrl(await RegisterAsync(http), NewVerifier()), "alice", true);
        using var back = await http.GetAsync(await AtSchwabAsync(r.Headers.Location!.OriginalString, "alice"), Ct);
        Assert.Equal(HttpStatusCode.BadGateway, back.StatusCode);
        Assert.Contains(expected, await back.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("broken")]
    [InlineData("refused")]
    public async Task Disconnecting_works_without_a_connection_to_Schwab(string trouble)
    {
        await using var h = await StartAsync(services: s => s.AddHttpClient(SchwabMcp.Server.Auth.SchwabLogin.ClientName).AddHttpMessageHandler(() => new Trouble("/v1/oauth/revoke", trouble)));
        var c = await h.ConnectAsAsync();
        Assert.Contains("did not confirm", (string)(await c.CallAsync("disconnect"))["warning"]!);
        Assert.True(await h.Service<SchwabMcp.Server.Auth.SchwabLogin>().RevokeAsync(h.IdOf("alice"), Ct)); // nothing left to revoke
    }

    private sealed class Trouble(string path, string kind) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => request.RequestUri!.AbsolutePath != path ? base.SendAsync(request, ct)
            : throw (kind switch { "timeout" => new TaskCanceledException(), "broken" => new IOException(), _ => (Exception)new HttpRequestException() });
    }
}
