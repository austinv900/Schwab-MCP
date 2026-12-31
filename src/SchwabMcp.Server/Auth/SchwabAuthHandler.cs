using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Storage;

namespace SchwabMcp.Server.Auth;

/// <summary>Issues and checks the access tokens that MCP clients send.</summary>
public sealed class AccessTokens(Sealer sealer, ServerOptions options, TimeProvider time)
{
    private const string Purpose = "access-token";
    private sealed record Token(string GrantId, long Exp);

    public string Issue(ClientGrant grant) =>
        sealer.Seal(new Token(grant.Id, time.GetUtcNow().Add(options.AccessTokenLifetime).ToUnixTimeSeconds()), Purpose);

    public string? GrantId(string? token) =>
        sealer.Open<Token>(token, Purpose) is { } t && t.Exp > time.GetUtcNow().ToUnixTimeSeconds() ? t.GrantId : null;
}

public sealed class SchwabAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions, ILoggerFactory logger, UrlEncoder encoder,
    AccessTokens tokens, ConnectionStore store, ServerOptions options) : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    public const string SchemeName = "Schwab";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header) ||
            !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(AuthenticateResult.NoResult());

        // Checked on every request, so disconnecting takes effect at once. An ended Schwab login also fails here:
        // the 401 is what makes MCP clients offer to sign in again.
        if (tokens.GrantId(header.Parameter) is not { } id || store.FindGrant(id) is not { } grant || !store.IsLoginLive(grant.UserId))
            return Task.FromResult(AuthenticateResult.Fail("The access token is invalid or has expired."));

        Context.Items[HttpCurrentUser.ItemKey] = new SignedInUser(grant.UserId, grant.Scopes, grant.MaxOrderCost);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, grant.UserId), .. grant.Scopes.Select(s => new Claim("scope", s))], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{options.PublicBaseUrl}/.well-known/oauth-protected-resource/mcp\"" +
            (Request.Headers.Authorization.Count > 0 ? ", error=\"invalid_token\"" : "");
        return Task.CompletedTask;
    }
}
