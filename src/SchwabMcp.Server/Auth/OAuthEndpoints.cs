using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Storage;

namespace SchwabMcp.Server.Auth;

/// <summary>
/// A small OAuth 2.1 authorization server in front of Schwab's. MCP clients register and use PKCE; people sign in with
/// their own Schwab app, and are identified by the customer id Schwab reports afterwards.
/// </summary>
public static class OAuthEndpoints
{
    private const string RequestPurpose = "authorization-request", ClientPurpose = "client";
    private const string BrowserCookie = "schwab-mcp-signin";

    private sealed record Client(string Name, string[] Redirects);

    public static void MapSchwabOAuth(this IEndpointRouteBuilder app)
    {
        app.MapGet("/.well-known/oauth-protected-resource", ResourceMetadata);
        app.MapGet("/.well-known/oauth-protected-resource/mcp", ResourceMetadata);
        app.MapGet("/.well-known/oauth-authorization-server", (ServerOptions o) => Results.Json(new
        {
            issuer = o.PublicBaseUrl,
            authorization_endpoint = o.PublicBaseUrl + "/oauth/authorize",
            token_endpoint = o.PublicBaseUrl + "/oauth/token",
            registration_endpoint = o.PublicBaseUrl + "/oauth/register",
            scopes_supported = Supported(o),
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "none" },
            code_challenge_methods_supported = new[] { "S256" },
            authorization_response_iss_parameter_supported = true,
        }));

        var pages = app.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var headers = context.HttpContext.Response.Headers;
            headers.CacheControl = "no-store";
            headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            return await next(context);
        });
        pages.MapPost("/oauth/register", RegisterAsync);
        pages.MapGet("/oauth/authorize", Authorize);
        pages.MapPost("/oauth/authorize", StartAsync).DisableAntiforgery();
        pages.MapPost("/oauth/paste", PasteAsync).DisableAntiforgery();
        pages.MapGet("/schwab/callback", CallbackAsync);
        pages.MapPost("/oauth/token", TokenAsync).DisableAntiforgery();
    }

    private static string[] Supported(ServerOptions options) => options.CanTrade ? Scopes.All : [Scopes.Read];

    private static IResult ResourceMetadata(ServerOptions o) => Results.Json(new
    {
        resource = o.PublicBaseUrl + "/mcp",
        authorization_servers = new[] { o.PublicBaseUrl },
        scopes_supported = Supported(o),
        bearer_methods_supported = new[] { "header" },
        resource_name = "Schwab MCP server",
    });

    // ---------- Client registration ----------

    /// <summary>Nothing is stored: the client id is the registration itself, encrypted.</summary>
    private static async Task<IResult> RegisterAsync(HttpRequest request, ServerOptions options, Sealer sealer)
    {
        JsonNode? body;
        try { body = await JsonNode.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted); }
        catch (JsonException) { return OAuthError("invalid_client_metadata", "Send a JSON object."); }
        var redirects = (body is JsonObject ? body["redirect_uris"] as JsonArray : null)?.Select(r => r?.ToString() ?? "").ToArray() ?? [];
        if (redirects.Length is 0 or > 10 || redirects.Any(r => r.Length > 500 || !IsAllowedRedirect(r, options)))
            return OAuthError("invalid_redirect_uri", "A redirect address is not allowed here. The server owner can add it to ALLOWED_REDIRECTS.");
        var name = body.Str("client_name") is { } n ? new string([.. n.Where(ch => !char.IsControl(ch)).Take(80)]) : "An MCP client";
        return Results.Json(new
        {
            client_id = sealer.Seal(new Client(name, redirects), ClientPurpose),
            client_name = name,
            redirect_uris = redirects,
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none",
        }, statusCode: 201);
    }

    internal static bool IsAllowedRedirect(string value, ServerOptions options)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || value.Contains('#') ||
            value.Any(char.IsControl) || value.Contains('\\')) return false;
        if (uri.Scheme == "http") return uri.Host is "localhost" or "127.0.0.1" or "[::1]";
        if (options.AllowedRedirects.Contains(value)) return true;
        return uri.Scheme == "https" && uri.IsDefaultPort && options.AllowedRedirects.Contains(uri.Host);
    }

    /// <summary>Exact match, except that apps on the same computer may pick any port (RFC 8252).</summary>
    internal static bool RedirectMatches(string registered, string used)
    {
        if (registered == used) return true;
        return Uri.TryCreate(registered, UriKind.Absolute, out var a) && Uri.TryCreate(used, UriKind.Absolute, out var b) &&
            a.Scheme == "http" && b.Scheme == "http" && a.IsLoopback && a.Host == b.Host && a.PathAndQuery == b.PathAndQuery;
    }

    // ---------- Sign-in pages ----------

    private static IResult Authorize(HttpRequest http, ServerOptions options, Sealer sealer, TimeProvider time)
    {
        string? Param(string name) => http.Query[name] is { Count: 1 } v ? v[0] : null;

        // Never redirect until both of these are known to be good.
        if (sealer.Open<Client>(Param("client_id"), ClientPurpose) is not { } client)
            return SignInPages.Problem("This client isn't registered with this server. Remove the server from your MCP client and add it again.");
        if (Param("redirect_uri") is not { } redirect || !IsAllowedRedirect(redirect, options) || !client.Redirects.Any(r => RedirectMatches(r, redirect)))
            return SignInPages.Problem("This client asked to return to an address that isn't allowed.");

        IResult Fail(string error, string? description = null) =>
            Results.Redirect(ReturnUrl(redirect, options, ("error", error), ("error_description", description), ("state", Param("state"))));
        if (Param("response_type") != "code") return Fail("unsupported_response_type");
        if (Param("code_challenge_method") != "S256" || Param("code_challenge") is not { Length: 43 } challenge)
            return Fail("invalid_request", "PKCE with S256 is required.");
        if (Param("resource") is { } resource && resource.TrimEnd('/') != options.PublicBaseUrl + "/mcp" && resource.TrimEnd('/') != options.PublicBaseUrl)
            return Fail("invalid_target");
        if (Scopes.Resolve(Param("scope"), Supported(options)) is not { } scopes) return Fail("invalid_scope");

        var request = new AuthorizationRequest(Param("client_id")!, client.Name, redirect, challenge, Param("state"), scopes,
            time.GetUtcNow().AddMinutes(30).ToUnixTimeSeconds());
        return SignInPages.Form(sealer.Seal(request, RequestPurpose), request, options);
    }

    private static async Task<IResult> StartAsync(HttpContext context, ServerOptions options, Sealer sealer, SchwabLogin login,
        OneTimeStore<PendingSignIn> pending, SignInLimiter limiter, TimeProvider time)
    {
        var form = await ReadFormAsync(context);
        var sealedRequest = form("request");
        if (sealer.Open<AuthorizationRequest>(sealedRequest, RequestPurpose) is not { } request || request.Exp < time.GetUtcNow().ToUnixTimeSeconds())
            return SignInPages.Problem("This sign-in has expired. Start again from your MCP client.");
        IResult Again(string error) => SignInPages.Form(sealedRequest!, request, options, error);
        if (!limiter.TryAcquire(context)) return SignInPages.Problem("Too many sign-in attempts. Wait a minute.", 429);

        if (form("app_key") is not { Length: > 0 and <= 200 } key || form("app_secret") is not { Length: > 0 and <= 200 } secret) return Again("Enter both the app key and the app secret.");
        if (options.AllowedAppKeys.Count > 0 && !options.AllowedAppKeys.Contains(key)) return Again("This app key isn't on this server's allowed list. Ask its owner to add it.");

        var local = form("callback") == "local";
        var callback = local ? form("local_callback") ?? "" : options.CallbackUrl;
        if (local && !(Uri.TryCreate(callback, UriKind.Absolute, out var u) && u is { Scheme: "https", Host: "127.0.0.1" } && u.UserInfo.Length == 0))
            return Again("The local callback address must start with https://127.0.0.1 and match your Schwab app exactly.");

        var trade = form("access") == "trade" && request.Scopes.Contains(Scopes.Trade) && options.CanTrade;
        decimal? cap = null;
        if (trade && form("max_order_cost") is { Length: > 0 } text)
        {
            if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
                return Again("The limit per order must be an amount above 0, such as 500.");
            cap = amount;
        }

        // The cookie ties the rest of this sign-in to this browser. Without it, someone could send another person
        // a half-finished sign-in link and receive access to that person's account.
        var browser = Sealer.NewSecret();
        var id = pending.Add(new PendingSignIn(request, key, secret, callback, trade ? Scopes.All : [Scopes.Read], cap, browser));
        context.Response.Cookies.Append(BrowserCookie, browser, new CookieOptions
        {
            HttpOnly = true, Secure = options.PublicBaseUrl.StartsWith("https:", StringComparison.Ordinal), SameSite = SameSiteMode.Lax, Path = "/", MaxAge = PendingLifetime,
        });
        var url = login.AuthorizeUrl(key, callback, id);
        return local ? SignInPages.Paste(id, url, callback) : Results.Redirect(url);
    }

    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(15);

    private static Task<IResult> CallbackAsync(HttpContext context, FinishSignIn finish) =>
        finish.RunAsync(context, context.Request.Query["state"], context.Request.Query["code"], fromPaste: false);

    private static async Task<IResult> PasteAsync(HttpContext context, FinishSignIn finish, OneTimeStore<PendingSignIn> pending, SchwabLogin login)
    {
        var form = await ReadFormAsync(context);
        var id = form("pending");
        if (pending.Peek(id) is not { } p) return SignInPages.Problem("This sign-in has expired. Start again from your MCP client.");
        var query = Uri.TryCreate(form("url")?.Trim(), UriKind.Absolute, out var url) ? QueryHelpers.ParseQuery(url.Query) : [];
        if (!query.TryGetValue("code", out var code) || !query.TryGetValue("state", out var state) || state != id)
            return SignInPages.Paste(id!, login.AuthorizeUrl(p.AppKey, p.Callback, id!), p.Callback, "That address isn't the one from this sign-in. Copy the whole address, including everything after the question mark.");
        return await finish.RunAsync(context, id, code, fromPaste: true);
    }

    /// <summary>The last step of both routes: checks the browser, redeems Schwab's code and returns to the MCP client.</summary>
    public sealed class FinishSignIn(OneTimeStore<PendingSignIn> pending, OneTimeStore<IssuedCode> codes, SchwabLogin login, IHttpClientFactory clients,
        ConnectionStore store, AccountCache accounts, Sealer sealer, ServerOptions options, ILogger<FinishSignIn> logger)
    {
        public async Task<IResult> RunAsync(HttpContext context, string? state, string? code, bool fromPaste)
        {
            if (pending.Peek(state) is not { } p || p.Callback == options.CallbackUrl == fromPaste || !Secrets.Same(context.Request.Cookies[BrowserCookie], p.BrowserSecret))
                return SignInPages.Problem("This sign-in has expired or was started in another browser. Start again from your MCP client.");
            if (pending.Take(state) is null) return SignInPages.Problem("This sign-in was already used. Start again from your MCP client.");
            context.Response.Cookies.Delete(BrowserCookie);

            IResult Back(params (string, string?)[] values) => Results.Redirect(ReturnUrl(p.Request.RedirectUri, options, [.. values, ("state", p.Request.State)]));
            if (string.IsNullOrEmpty(code)) return Back(("error", "access_denied"), ("error_description", "Access was not approved at Schwab."));
            try
            {
                var connection = await login.ExchangeCodeAsync(p.AppKey, p.AppSecret, code, p.Callback, context.RequestAborted);
                var customer = await GetCustomerIdAsync(connection, context.RequestAborted);
                var userId = sealer.Fingerprint(customer, "user");
                store.Save(userId, connection);
                accounts.Forget(userId); // the accounts linked to this login may have changed
                logger.LogInformation("User {User} signed in with {Client}", userId, p.Request.ClientName);
                return Back(("code", codes.Add(new IssuedCode(p.Request, userId, p.Scopes, p.MaxOrderCost))));
            }
            catch (LoginRejectedException ex) { return SignInPages.Problem(ex.Message); }
            catch (SchwabApiException ex) { return SignInPages.Problem(ex.Message, 502); }
        }

        /// <summary>Identity comes from Schwab, never from anything typed into the form.</summary>
        private async Task<string> GetCustomerIdAsync(SchwabConnection connection, CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, options.SchwabUrl + "/trader/v1/userPreference");
                request.Headers.Authorization = new("Bearer", connection.AccessToken);
                using var response = await clients.CreateClient(SchwabLogin.ClientName).SendAsync(request, ct);
                if (response.IsSuccessStatusCode && JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) is { } json)
                {
                    // Documented as an object and observed as a one-item list, so both are accepted.
                    var preferences = json is JsonArray list ? list.FirstOrDefault() : json;
                    if (preferences.Items("streamerInfo").FirstOrDefault().Str("schwabClientCustomerId") is { } id) return id;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { logger.LogWarning("Reading the Schwab customer id failed: {Reason}", ex.GetType().Name); }
            throw new SchwabApiException("Signed in, but Schwab did not say which customer this is. Try again shortly.");
        }
    }

    // ---------- Tokens ----------

    private static async Task<IResult> TokenAsync(HttpContext context, ServerOptions options, OneTimeStore<IssuedCode> codes, ConnectionStore store,
        AccessTokens tokens, SignInLimiter limiter)
    {
        if (!context.Request.HasFormContentType) return OAuthError("invalid_request", "Send application/x-www-form-urlencoded.");
        var form = await ReadFormAsync(context);

        ClientGrant grant;
        string refresh;
        switch (form("grant_type"))
        {
            case "authorization_code":
                if (codes.Take(form("code")) is not { } code || code.Request.ClientId != form("client_id") || code.Request.RedirectUri != form("redirect_uri") ||
                    !PkceMatches(form("code_verifier"), code.Request.Challenge)) return OAuthError("invalid_grant");
                (grant, refresh) = store.CreateGrant(code.UserId, code.Request.ClientName, code.Scopes, code.MaxOrderCost, options.RefreshTokenLifetime);
                break;
            case "refresh_token":
                if (!limiter.TryAcquire(context)) return OAuthError("temporarily_unavailable", "Too many attempts. Wait a minute.", 429);
                if (store.RotateGrant(form("refresh_token"), options.RefreshTokenLifetime) is not var (rotated, next)) return OAuthError("invalid_grant");
                // Refusing here is what makes the client open the sign-in page once Schwab's 7 days are up.
                if (!store.IsLoginLive(rotated.UserId)) return OAuthError("invalid_grant", "The Schwab login has ended. Sign in again.");
                (grant, refresh) = (rotated, next);
                break;
            default:
                return OAuthError("unsupported_grant_type");
        }
        return Results.Json(new
        {
            access_token = tokens.Issue(grant),
            token_type = "Bearer",
            expires_in = (int)options.AccessTokenLifetime.TotalSeconds,
            refresh_token = refresh,
            scope = string.Join(' ', grant.Scopes),
        });
    }

    private static bool PkceMatches(string? verifier, string challenge) =>
        verifier is { Length: >= 43 and <= 128 } && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))), Encoding.ASCII.GetBytes(challenge));

    // ---------- Helpers ----------

    private static async Task<Func<string, string?>> ReadFormAsync(HttpContext context)
    {
        if (!context.Request.HasFormContentType) return _ => null;
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        return name => form[name] is { Count: 1 } v ? v[0] : null;
    }

    private static string ReturnUrl(string redirect, ServerOptions options, params (string Name, string? Value)[] values)
    {
        var target = new StringBuilder(redirect);
        var separator = redirect.Contains('?') ? '&' : '?';
        foreach (var (name, value) in values.Append(("iss", options.PublicBaseUrl)))
        {
            if (value is null) continue;
            target.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }
        return target.ToString();
    }

    private static IResult OAuthError(string code, string? description = null, int status = 400) =>
        Results.Json(description is null ? new Dictionary<string, string> { ["error"] = code }
            : new Dictionary<string, string> { ["error"] = code, ["error_description"] = description }, statusCode: status);
}

/// <summary>Limits sign-in and refresh attempts per address.</summary>
public sealed class SignInLimiter(ServerOptions options) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _attempts = PartitionedRateLimiter.Create<string, string>(ip =>
        RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = options.LoginAttemptsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
        }));

    public bool TryAcquire(HttpContext context)
    {
        using var lease = _attempts.AttemptAcquire(context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        return lease.IsAcquired;
    }

    public void Dispose() => _attempts.Dispose();
}
