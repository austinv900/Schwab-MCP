using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using SchwabMcp.Server.Auth;

namespace SchwabMcp.Server.Api;

public sealed record AccountRef(string Hash, string Masked)
{
    public string Last4 => Masked[^4..];
}

/// <summary>Schwab's REST endpoints, always acting as the current user.</summary>
public sealed class SchwabApi(SchwabHttp http, ICurrentUser user, AccountCache accounts)
{
    public async Task<JsonNode> GetAsync(string path, Query? query, CancellationToken ct) =>
        (await http.SendAsync(user.UserId, HttpMethod.Get, path, query, null, ct)).Json;

    public Task<SchwabResponse> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct) =>
        http.SendAsync(user.UserId, method, path, null, body, ct);

    public async Task<IReadOnlyList<AccountRef>> GetAccountRefsAsync(CancellationToken ct)
    {
        if (accounts.Get(user.UserId) is { } known) return known;
        var list = (await GetAsync("/trader/v1/accounts/accountNumbers", null, ct) as JsonArray ?? [])
            .Where(a => a.Str("hashValue") is not null && a.Str("accountNumber") is not null)
            .Select(a => new AccountRef(a.Str("hashValue")!, JsonShaping.Mask(a.Str("accountNumber")!))).ToList();
        accounts.Set(user.UserId, list);
        return list;
    }

    /// <summary>Finds an account by its id or last four digits. It can be left out when there is only one.</summary>
    public async Task<AccountRef> ResolveAccountAsync(string? account, CancellationToken ct)
    {
        var all = await GetAccountRefsAsync(ct);
        if (all.Count == 0) throw new ArgumentException("This Schwab login has no linked accounts. Link them when signing in to Schwab.");
        var choices = string.Join(", ", all.Select(a => a.Masked));
        if (string.IsNullOrWhiteSpace(account))
            return all.Count == 1 ? all[0] : throw new ArgumentException($"Say which account to use: {choices}.");
        var wanted = account.Trim();
        var matches = all.Where(a => a.Hash == wanted || a.Last4 == wanted.TrimStart('*')).ToList();
        return matches.Count == 1 ? matches[0]
            : throw new ArgumentException(matches.Count == 0 ? $"No account matches '{account}'. Choose one of: {choices}."
                : "More than one account ends in those digits. Use the account_id from list_accounts.");
    }

    public async Task<JsonNode> GetAccountAsync(AccountRef account, bool positions, CancellationToken ct) =>
        (await GetAsync($"/trader/v1/accounts/{account.Hash}", new Query { { "fields", positions ? "positions" : null } }, ct))["securitiesAccount"] ?? new JsonObject();

    /// <summary>Orders entered in this period, in every account if none is given.</summary>
    public async Task<List<JsonObject>> GetOrdersAsync(string? accountHash, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        [.. (await GetAsync(accountHash is null ? "/trader/v1/orders" : $"/trader/v1/accounts/{accountHash}/orders", new Query { { "fromEnteredTime", from }, { "toEnteredTime", to }, { "maxResults", 3000 } }, ct)
            as JsonArray ?? []).OfType<JsonObject>()];
}

/// <summary>Remembers each user's account list briefly, because nearly every account call needs it.</summary>
public sealed class AccountCache : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    public IReadOnlyList<AccountRef>? Get(string userId) => _cache.Get<IReadOnlyList<AccountRef>>(userId);
    public void Set(string userId, IReadOnlyList<AccountRef> accounts) => _cache.Set(userId, accounts, TimeSpan.FromMinutes(10));
    public void Forget(string userId) => _cache.Remove(userId);
    public void Dispose() => _cache.Dispose();
}
