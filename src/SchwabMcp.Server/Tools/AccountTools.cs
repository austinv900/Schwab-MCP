using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Storage;
using SchwabMcp.Server.Streaming;

namespace SchwabMcp.Server.Tools;

[McpServerToolType]
public sealed class AccountTools(SchwabApi api, ICurrentUser user, ConnectionStore store, SchwabLogin login, AccountCache accounts, ServerOptions options, TimeProvider time, StreamHub hub)
{
    internal const string AccountHelp = "Account id from list_accounts, or its last 4 digits. Can be left out if there is only one account.";
    private static readonly string[] TransactionTypes =
    [
        "TRADE", "RECEIVE_AND_DELIVER", "DIVIDEND_OR_INTEREST", "ACH_RECEIPT", "ACH_DISBURSEMENT", "CASH_RECEIPT", "CASH_DISBURSEMENT",
        "ELECTRONIC_FUND", "WIRE_OUT", "WIRE_IN", "JOURNAL", "MEMORANDUM", "MARGIN_CALL", "MONEY_MARKET", "SMA_ADJUSTMENT",
    ];

    [McpServerTool(Name = "get_connection_status", ReadOnly = true)]
    [Description("When the Schwab login ends, whether this client may trade, and the limits on its orders.")]
    public Task<string> GetConnectionStatus() => ToolSupport.Run(() =>
    {
        var expires = store.LoginExpires(user.UserId) ?? throw new SignedOutException();
        var caps = new[] { options.MaxOrderCostUsd, user.MaxOrderCost }.Where(c => c is not null).ToList();
        var canTrade = options.CanTrade && user.Scopes.Contains(Scopes.Trade);
        return Task.FromResult<object?>(new
        {
            schwab_login_ends = expires,
            hours_left = Math.Round((expires - time.GetUtcNow()).TotalHours, 1),
            can_trade = canTrade,
            max_order_cost = canTrade ? caps.Count > 0 ? caps.Min()!.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "no limit" : null,
            undefined_risk_allowed = canTrade ? options.AllowUndefinedRisk : (bool?)null,
            note = "Schwab ends every login after 7 days. Your MCP client will then ask you to sign in again.",
        });
    });

    [McpServerTool(Name = "list_accounts", ReadOnly = true)]
    [Description("The user's Schwab accounts with their type and total value. Account numbers are masked.")]
    public Task<string> ListAccounts(CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var refs = await api.GetAccountRefsAsync(ct);
        var details = await Task.WhenAll(refs.Select(a => api.GetAccountAsync(a, false, ct)));
        return new
        {
            accounts = refs.Zip(details, (a, d) => new
            {
                account_id = a.Hash,
                number = a.Masked,
                type = d.Str("type"),
                total_value = d["currentBalances"].Dec("liquidationValue"),
                cash = Cash(d),
                closing_only = d.Flag("isClosingOnlyRestricted") is true ? true : (bool?)null,
                day_trader = d.Flag("isDayTrader"),
            }),
        };
    });

    [McpServerTool(Name = "get_balances", ReadOnly = true)]
    [Description("Cash, buying power, margin and total value for one account.")]
    public Task<string> GetBalances([Description(AccountHelp)] string? account = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var a = await api.ResolveAccountAsync(account, ct);
        var d = await api.GetAccountAsync(a, false, ct);
        return new
        {
            account = a.Masked,
            type = d.Str("type"),
            day_trades_in_last_5_days = d.Dec("roundTrips"),
            current = ToolSupport.Pruned(d["currentBalances"]),
            // What the balances would be if every open order filled.
            projected = ToolSupport.Pruned(d["projectedBalances"]),
            start_of_day = ToolSupport.Pruned(d["initialBalances"]),
        };
    });

    [McpServerTool(Name = "get_positions", ReadOnly = true)]
    [Description("Open positions in one account, largest first, with cost, market value and today's and total profit or loss.")]
    public Task<string> GetPositions([Description(AccountHelp)] string? account = null,
        [Description("Only positions in this symbol, including options on it.")] string? symbol = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var a = await api.ResolveAccountAsync(account, ct);
        var d = await api.GetAccountAsync(a, true, ct);
        var wanted = symbol is null ? null : ToolSupport.Symbol(symbol);
        var positions = d.Items("positions").Select(Position.From)
            .Where(p => wanted is null || p.Symbol == wanted || p.Underlying == wanted)
            .OrderByDescending(p => Math.Abs(p.MarketValue ?? 0)).ToList();
        return new
        {
            account = a.Masked,
            count = positions.Count,
            market_value = positions.Sum(p => p.MarketValue ?? 0),
            profit_today = positions.Sum(p => p.ProfitToday ?? 0),
            positions = positions.Select(p => p.View()),
        };
    });

    [McpServerTool(Name = "get_transactions", ReadOnly = true)]
    [Description("Trades, dividends, transfers and other account activity. Covers the last 60 days unless dates are given, up to a year at a time.")]
    public Task<string> GetTransactions([Description(AccountHelp)] string? account = null,
        [Description("ISO-8601 start.")] string? from = null, [Description("ISO-8601 end. Defaults to now.")] string? to = null,
        [Description("Such as trade, dividend_or_interest, ach_receipt, wire_in. All types if left out.")] string[]? types = null,
        string? symbol = null, [Description("1-500, newest first.")] int limit = 100, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        ToolSupport.Limit(limit, 500);
        var chosen = types is { Length: > 0 } ? types.Select(t => ToolSupport.Choice(t, "transaction type", TransactionTypes)).ToArray() : TransactionTypes;
        var (start, end) = Window(from, to);
        var a = await api.ResolveAccountAsync(account, ct);
        var json = await api.GetAsync($"/trader/v1/accounts/{a.Hash}/transactions", new Query
        {
            { "types", chosen }, { "startDate", start }, { "endDate", end }, { "symbol", symbol is null ? null : ToolSupport.Symbol(symbol) },
        }, ct);
        var all = (json as JsonArray ?? []).OfType<JsonObject>().OrderByDescending(t => t.Str("time") ?? t.Str("tradeDate"), StringComparer.Ordinal).ToList();
        return new { account = a.Masked, from = start, to = end, total = all.Count, transactions = all.Take(limit).Select(t => ToolSupport.Pruned(t)) };
    });

    [McpServerTool(Name = "disconnect", Destructive = true)]
    [Description("Signs out of Schwab for every MCP client of this user and deletes the stored login. Only use this when the user asks for it.")]
    public Task<string> Disconnect([Description("Also delete the user's saved watchlists, scans, alerts and webhooks.")] bool delete_my_data = false, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var revoked = await login.RevokeAsync(user.UserId, ct);
        store.DeleteConnection(user.UserId);
        store.DeleteGrants(user.UserId);
        accounts.Forget(user.UserId);
        await hub.CloseAsync(user.UserId); // last, so that it can't be opened again
        if (delete_my_data) store.DeleteUserData(user.UserId);
        return new
        {
            disconnected = true,
            data_deleted = delete_my_data,
            warning = revoked ? null : "The login was deleted here, but Schwab did not confirm that it was cancelled. It ends by itself within 7 days.",
        };
    });

    internal (DateTimeOffset Start, DateTimeOffset End) Window(string? from, string? to)
    {
        var end = ToolSupport.ParseDate(to, "to") ?? time.GetUtcNow();
        var start = ToolSupport.ParseDate(from, "from") ?? end.AddDays(-60);
        if (start > end) throw new ArgumentException("'from' must be before 'to'.");
        if (end - start > TimeSpan.FromDays(365)) throw new ArgumentException("Schwab allows at most one year at a time. Use a shorter range.");
        return (start, end);
    }

    internal static decimal? Cash(JsonNode? account) =>
        account?["currentBalances"].Dec("cashBalance") ?? account?["currentBalances"].Dec("totalCash");
}
