using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Storage;

namespace SchwabMcp.Server.Auth;

/// <summary>Schwab refused the app key, secret or code.</summary>
public sealed class LoginRejectedException(string message) : Exception(message);

/// <summary>Talks to Schwab's OAuth endpoints and keeps each user's access token fresh.</summary>
public sealed class SchwabLogin(IHttpClientFactory clients, ConnectionStore store, ServerOptions options, TimeProvider time, ILogger<SchwabLogin> logger)
{
    public const string ClientName = "schwab";
    /// <summary>Schwab ends every login after 7 days, and nothing extends it.</summary>
    public static readonly TimeSpan LoginLifetime = TimeSpan.FromDays(7);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public string AuthorizeUrl(string appKey, string callback, string state) =>
        options.SchwabUrl + "/v1/oauth/authorize" + new Query
        {
            { "response_type", "code" }, { "client_id", appKey }, { "redirect_uri", callback }, { "state", state },
        };

    public async Task<SchwabConnection> ExchangeCodeAsync(string appKey, string appSecret, string code, string callback, CancellationToken ct)
    {
        var started = time.GetUtcNow();
        var (status, json) = await PostTokenAsync(appKey, appSecret, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = callback,
        }, ct);
        if (status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            throw new LoginRejectedException("Schwab did not accept this sign-in. Check the app key, app secret and callback address, then try again.");
        if (json is null || json.Str("access_token") is not { } access || json.Str("refresh_token") is not { } refresh)
            throw new SchwabApiException("Schwab could not complete the sign-in. Try again shortly.", status);
        return new SchwabConnection(appKey, appSecret, access, refresh, AccessExpiry(json), started.Add(LoginLifetime).ToUnixTimeSeconds());
    }

    /// <param name="rejected">An access token Schwab just refused, which must not be handed out again.</param>
    public async Task<string> GetAccessTokenAsync(string userId, string? rejected, CancellationToken ct)
    {
        if (Usable(Live(userId), rejected) is { } token) return token;

        var gate = _gates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Another request may have refreshed while this one waited.
            var current = Live(userId);
            if (Usable(current, rejected) is { } fresh) return fresh;

            var (status, json) = await PostTokenAsync(current.AppKey, current.AppSecret, new()
            {
                ["grant_type"] = "refresh_token", ["refresh_token"] = current.RefreshToken,
            }, ct);
            if (status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                logger.LogInformation("Schwab ended the login for user {User}", userId);
                store.DeleteConnection(userId);
                throw new SignedOutException();
            }
            if (json?.Str("access_token") is not { } access)
                throw new SchwabApiException("Schwab could not renew the login right now. Try again shortly.", status);
            store.Save(userId, current with
            {
                AccessToken = access, AccessExpires = AccessExpiry(json), RefreshToken = json.Str("refresh_token") ?? current.RefreshToken,
            });
            return access;
        }
        finally { gate.Release(); }
    }

    /// <summary>Best effort: the local copy is deleted whether or not Schwab answers.</summary>
    public async Task<bool> RevokeAsync(string userId, CancellationToken ct)
    {
        if (store.Load(userId) is not { } c) return true;
        try
        {
            using var request = Request("/v1/oauth/revoke", c.AppKey, c.AppSecret, new() { ["token"] = c.RefreshToken, ["token_type_hint"] = "refresh_token" });
            using var response = await clients.CreateClient(ClientName).SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { return false; }
    }

    private SchwabConnection Live(string userId) =>
        store.Load(userId) is { } c && c.LoginExpires > time.GetUtcNow().ToUnixTimeSeconds() ? c : throw new SignedOutException();

    private string? Usable(SchwabConnection c, string? rejected) =>
        c.AccessToken != rejected && c.AccessExpires > time.GetUtcNow().ToUnixTimeSeconds() + 60 ? c.AccessToken : null;

    private long AccessExpiry(JsonNode json) => time.GetUtcNow().ToUnixTimeSeconds() + (long)(json.Dec("expires_in") ?? 1800);

    private async Task<(HttpStatusCode, JsonNode?)> PostTokenAsync(string appKey, string appSecret, Dictionary<string, string> form, CancellationToken ct)
    {
        try
        {
            using var request = Request("/v1/oauth/token", appKey, appSecret, form);
            using var response = await clients.CreateClient(ClientName).SendAsync(request, ct);
            // The body can echo credentials, so it is never logged or shown.
            var text = await response.Content.ReadAsStringAsync(ct);
            return (response.StatusCode, response.IsSuccessStatusCode ? JsonNode.Parse(text) : null);
        }
        catch (JsonException) { return (HttpStatusCode.BadGateway, null); }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new SchwabApiException("Could not reach Schwab to sign in. Try again shortly.", inner: ex);
        }
    }

    private HttpRequestMessage Request(string path, string appKey, string appSecret, Dictionary<string, string> form) =>
        new(HttpMethod.Post, options.SchwabUrl + path)
        {
            Content = new FormUrlEncodedContent(form),
            Headers = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{appKey}:{appSecret}"))) },
        };
}
