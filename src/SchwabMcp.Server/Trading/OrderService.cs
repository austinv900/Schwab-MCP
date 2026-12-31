using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Trading;

/// <summary>One gate per user: two orders at once could otherwise both count on the same shares or idempotency key.</summary>
public sealed class OrderGates
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    public SemaphoreSlim For(string userId) => _gates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
}

public sealed record OrderRequest(HttpMethod Method, string Path, JsonObject? Body, RiskResult? Risk);

/// <summary>The only way to Schwab for anything that trades: checks limits, records the attempt, and sends it once.</summary>
public sealed class OrderService(SchwabApi api, MarketData market, ICurrentUser user, ServerOptions options, OrderLog log, OrderGates gates, TimeProvider time)
{
    private const int MaxKeyLength = 100;

    public decimal? Cap => new[] { options.MaxOrderCostUsd, user.MaxOrderCost }.Min();

    public void RequirePermission()
    {
        if (!options.CanTrade) throw new OrderRefusedException("This server doesn't allow trading.");
        if (!user.Scopes.Contains(Scopes.Trade)) throw new OrderRefusedException("You signed in with read-only access. Reconnect this server and choose trading to place orders.");
    }

    public OrderPlan Parse(OrderInput input) => OrderPlan.Parse(input, time.GetUtcNow());

    public async Task<List<Holding>> HoldingsAsync(AccountRef account, CancellationToken ct) =>
        [.. (await api.GetAccountAsync(account, true, ct)).Items("positions").Select(Position.From).Where(p => p.Quantity != 0).Select(Holding.From)];

    public async Task<List<JsonObject>> OrdersAsync(string? hash, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        [.. (await api.GetAsync(hash is null ? "/trader/v1/orders" : $"/trader/v1/accounts/{hash}/orders", new Query { { "fromEnteredTime", from }, { "toEnteredTime", to }, { "maxResults", 3000 } }, ct)
            as JsonArray ?? []).OfType<JsonObject>()];

    public async Task<JsonObject> OrderAsync(AccountRef account, string id, CancellationToken ct) =>
        await api.GetAsync($"/trader/v1/accounts/{account.Hash}/orders/{id}", null, ct) as JsonObject ?? throw new ArgumentException($"There is no order {id} in this account.");

    /// <summary>Works out the risk without judging it.</summary>
    public async Task<RiskResult> AssessAsync(AccountRef account, OrderPlan plan, string? replacing, CancellationToken ct)
    {
        var quotes = await market.GetQuotesAsync(plan.Legs.Select(l => l.Symbol), ct);
        // Holdings only matter when closing, or when something might cover a sold call.
        if (plan.Legs.All(l => l is { Opens: true, Buys: true })) return OrderRisk.Assess(plan, quotes, [], []);
        var held = HoldingsAsync(account, ct);
        // Good-till-cancelled orders can be up to 6 months old.
        var orders = OrdersAsync(account.Hash, time.GetUtcNow().AddDays(-190), time.GetUtcNow().AddMinutes(1), ct);
        return OrderRisk.Assess(plan, quotes, await held, [.. OrderRisk.PendingSells(await orders, replacing)]);
    }

    /// <summary>Why this order may not be placed, or null if it may.</summary>
    public string? Objection(RiskResult risk)
    {
        if (risk.Undefined is { } why && !options.AllowUndefinedRisk) return $"The possible loss has no limit: {why}. This server only allows that with ALLOW_UNDEFINED_RISK=true.";
        return Cap is { } cap && risk.Cost > cap ? $"This order could cost or lose up to ${risk.Cost:0.00}, which is above the limit of ${cap:0.##} per order." : null;
    }

    public async Task<OrderRequest> CheckedAsync(HttpMethod method, string path, AccountRef account, OrderPlan plan, string? replacing, CancellationToken ct)
    {
        var risk = await AssessAsync(account, plan, replacing, ct);
        return Objection(risk) is { } no ? throw new OrderRefusedException(no) : new OrderRequest(method, path, plan.ToJson(), risk);
    }

    /// <param name="input">What the caller asked for. A repeated key must come with the same request.</param>
    /// <param name="prepare">Builds and checks the order. Runs under the user's gate, after the repeat check.</param>
    public async Task<object> SubmitAsync(string action, AccountRef account, object input, string? key, Func<Task<OrderRequest>> prepare, CancellationToken ct)
    {
        RequirePermission();
        key = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        if (key?.Length > MaxKeyLength) throw new ArgumentException($"'idempotency_key' can have at most {MaxKeyLength} characters.");
        var inputText = JsonSerializer.Serialize(input);
        var gate = gates.For(user.UserId);
        await gate.WaitAsync(ct);
        try
        {
            if (key is not null && log.Find(user.UserId, key) is { } earlier)
            {
                if (earlier.Input != inputText || earlier.Action != action || earlier.Account != account.Masked)
                    throw new ArgumentException("This idempotency_key was already used for a different order. Use a new key for a new order.");
                return new
                {
                    duplicate = true, status = earlier.Status == "accepted" ? "accepted" : "unknown", order_id = earlier.OrderId, first_sent = earlier.Time,
                    note = earlier.Status == "accepted" ? "This order was already placed with this key. Nothing was sent again."
                        : "This order was already sent, but its outcome is unknown. Nothing was sent again. Check list_orders and get_positions.",
                };
            }

            OrderRequest request;
            try { request = await prepare(); }
            catch (ArgumentException ex) { log.Refused(user.UserId, account.Masked, action, inputText, ex.Message); throw; }

            var id = log.Begin(user.UserId, account.Masked, action, inputText, request.Body?.ToJsonString() ?? "", key);
            string? orderId;
            try
            {
                // From here on, a client that hangs up must not interrupt the request: its outcome has to be recorded.
                var response = await api.SendAsync(request.Method, request.Path, request.Body, CancellationToken.None);
                orderId = response.Location?.TrimEnd('/').Split('/')[^1] is { Length: > 0 } last && last.All(char.IsAsciiDigit) ? last : null;
            }
            catch (SchwabApiException ex)
            {
                log.Finish(id, ex.OutcomeUnknown ? "unknown" : "rejected", null, ex.Message);
                throw;
            }
            catch { log.Finish(id, "unknown", null, "Unexpected error."); throw; }
            log.Finish(id, "accepted", orderId, null);

            return new
            {
                status = "accepted",
                order_id = orderId,
                account = account.Masked,
                worst_case_cost = request.Risk is { } r ? Math.Round(r.Cost, 2) : (decimal?)null,
                order = orderId is null ? null : await LatestAsync(account, orderId),
                note = "Accepted by Schwab, which doesn't mean filled. Check with get_order.",
            };
        }
        finally { gate.Release(); }
    }

    private async Task<object?> LatestAsync(AccountRef account, string id)
    {
        // The order is placed already. Failing to look it up must not make it look otherwise.
        try { return OrderViews.View(await OrderAsync(account, id, CancellationToken.None)); }
        catch (Exception ex) when (ex is SchwabApiException or ArgumentException) { return null; }
    }
}
