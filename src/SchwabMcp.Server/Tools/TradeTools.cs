using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Trading;

namespace SchwabMcp.Server.Tools;

/// <summary>Only registered when the server is configured for trading, and only shown to clients that may trade.</summary>
[McpServerToolType, Authorize(Policy = Scopes.Trade)]
public sealed class TradeTools(SchwabApi api, OrderService orders)
{
    private const string KeyHelp = "Any text that is unique to this order. If a call fails or times out, repeat it with the same key and it can't be placed twice.";

    [McpServerTool(Name = "preview_order", ReadOnly = true)]
    [Description("Checks an order without placing it: Schwab's warnings, commission and buying power, and whether this server's limits allow it.")]
    public Task<string> PreviewOrder(OrderInput order, [Description(AccountTools.AccountHelp)] string? account = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        orders.RequirePermission();
        var plan = orders.Parse(order);
        var a = await api.ResolveAccountAsync(account, ct);
        RiskResult? risk = null;
        string? objection;
        try { objection = orders.Objection(risk = await orders.AssessAsync(a, plan, null, ct)); }
        catch (OrderRefusedException ex) { objection = ex.Message; }
        var body = plan.ToJson();
        var json = (await api.SendAsync(HttpMethod.Post, $"/trader/v1/accounts/{a.Hash}/previewOrder", body, ct)).Json;
        var check = json["orderValidationResult"];
        var summary = json["orderStrategy"];
        return new
        {
            account = a.Masked,
            allowed_here = objection is null,
            refused_because = objection,
            worst_case_cost = risk is null ? null : (decimal?)Math.Round(risk.Cost, 2),
            undefined_risk = risk?.Undefined,
            schwab_rejects = Messages(check, "rejects"),
            schwab_warnings = Messages(check, "warns") is { } w ? w : Messages(check, "alerts"),
            commission = Fees(json["commissionAndFee"]?["commission"], "commissionLegs", "commissionValues"),
            fees = Fees(json["commissionAndFee"]?["fee"], "feeLegs", "feeValues"),
            balances_after = summary?["orderBalance"] is { } b ? ToolSupport.Pruned(b) : null,
            note = summary is null ? "Schwab gives no cost summary for grouped orders." : null,
            order_sent = body,
        };
    });

    private static List<string>? Messages(JsonNode? check, string name) =>
        check.Items(name).Select(m => m.Str("activityMessage") ?? m.Str("message") ?? m.Str("validationRuleName") ?? m.ToJsonString()).ToList() is { Count: > 0 } list ? list : null;

    private static decimal? Fees(JsonNode? node, string legs, string values) =>
        node is null ? null : node.Items(legs).SelectMany(l => l.Items(values)).Sum(v => v.Dec("value") ?? 0);

    [McpServerTool(Name = "place_order", Destructive = true)]
    [Description("Places a real order with real money, immediately and without asking again. Supports stocks, ETFs, options, combinations of up to four legs, and brackets (take_profit and stop_loss).")]
    public Task<string> PlaceOrder(OrderInput order, [Description(AccountTools.AccountHelp)] string? account = null, [Description(KeyHelp)] string? idempotency_key = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        orders.RequirePermission();
        var plan = orders.Parse(order);
        var a = await api.ResolveAccountAsync(account, ct);
        return await orders.SubmitAsync("place", a, order, idempotency_key, () => orders.CheckedAsync(HttpMethod.Post, Path(a), a, plan, null, ct), ct);
    });

    private static string Path(AccountRef a, string? id = null) => $"/trader/v1/accounts/{a.Hash}/orders" + (id is null ? "" : "/" + id);

    [McpServerTool(Name = "replace_order", Destructive = true)]
    [Description("Changes the price or quantity of a working order. Schwab cancels it and places a new one with a new id. The part that already filled is not affected.")]
    public Task<string> ReplaceOrder(string order_id, [Description("New limit or net price.")] decimal? price = null, [Description("New stop price.")] decimal? stop_price = null,
        [Description("New quantity, for one-leg orders. The unfilled quantity if left out.")] decimal? quantity = null,
        [Description(AccountTools.AccountHelp)] string? account = null, [Description(KeyHelp)] string? idempotency_key = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        orders.RequirePermission();
        var id = ToolSupport.Id(order_id, "order_id");
        if (price is null && stop_price is null && quantity is null) throw new ArgumentException("Give a new 'price', 'stop_price' or 'quantity'.");
        var a = await api.ResolveAccountAsync(account, ct);
        return await orders.SubmitAsync("replace", a, new { id, price, stop_price, quantity }, idempotency_key, async () =>
        {
            var old = await orders.OrderAsync(a, id, ct);
            if (!OrderViews.IsOpen(old.Str("status"))) throw new ArgumentException($"Order {id} is {old.Str("status")?.ToLowerInvariant()}, so it can't be changed.");
            if (old.Str("orderStrategyType") is not (null or "SINGLE") || old.Items("childOrderStrategies").Any())
                throw new ArgumentException("Bracket and one-cancels-other orders can't be changed as a whole. Cancel it and place a new one, or replace one of its related_orders.");
            if (old.Str("orderType") is not ("LIMIT" or "STOP" or "STOP_LIMIT" or "NET_DEBIT" or "NET_CREDIT") and var other) throw new ArgumentException($"A {other?.ToLowerInvariant()} order can't be changed. Cancel it and place a new one.");
            var type = old.Str("orderType")!;
            var legs = old.Items("orderLegCollection").ToList();
            if (quantity is not null && legs.Count != 1) throw new ArgumentException("The quantity of a combination can't be changed. Cancel it and place a new one.");
            var share = old.Dec("quantity") is > 0 and var q && old.Dec("remainingQuantity") is { } left ? left / q : 1;
            var plan = orders.Parse(new OrderInput(
                [.. legs.Select(l => new OrderLegInput(l["instrument"].Str("symbol") ?? "", l.Str("instruction") ?? "", quantity ?? (l.Dec("quantity") ?? 0) * share))],
                type, price ?? (type == "STOP" ? null : old.Dec("price")), stop_price ?? (type.StartsWith("STOP", StringComparison.Ordinal) ? old.Dec("stopPrice") : null), duration: old.Str("duration") ?? "DAY", session: old.Str("session") ?? "NORMAL",
                cancel_date: old.Str("duration") == "GOOD_TILL_CANCEL" && DateTimeOffset.TryParse(old.Str("cancelTime"), out var end) ? MarketTime.Day(end).ToString("yyyy-MM-dd") : null));
            return await orders.CheckedAsync(HttpMethod.Put, Path(a, id), a, plan, id, ct);
        }, ct);
    });

    [McpServerTool(Name = "cancel_order", Destructive = true)]
    [Description("Cancels a working order. Parts that already filled stay filled.")]
    public Task<string> CancelOrder(string order_id, [Description(AccountTools.AccountHelp)] string? account = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        orders.RequirePermission();
        var id = ToolSupport.Id(order_id, "order_id");
        var a = await api.ResolveAccountAsync(account, ct);
        await orders.SubmitAsync("cancel", a, new { id }, null, () => Task.FromResult(new OrderRequest(HttpMethod.Delete, Path(a, id), null, null)), ct);
        return new { cancel_requested = true, order_id = id, note = "Schwab accepted the request. An order can still fill at the last moment, so check with get_order." };
    });

    [McpServerTool(Name = "close_position", Destructive = true)]
    [Description("Places a real order that closes all or part of a position, long or short, immediately and without asking again.")]
    public Task<string> ClosePosition([Description("The symbol exactly as get_positions shows it.")] string symbol,
        [Description("market or limit.")] string order_type = "market", [Description("For limit orders.")] decimal? price = null,
        [Description("How many to close. All of them if left out.")] decimal? quantity = null, [Description("day or good_till_cancel.")] string duration = "day",
        [Description(AccountTools.AccountHelp)] string? account = null, [Description(KeyHelp)] string? idempotency_key = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        orders.RequirePermission();
        var s = ToolSupport.Symbol(symbol);
        var type = ToolSupport.Choice(order_type, "order_type", "MARKET", "LIMIT");
        var a = await api.ResolveAccountAsync(account, ct);
        return await orders.SubmitAsync("close", a, new { s, type, price, quantity, duration }, idempotency_key, async () =>
        {
            var held = await HeldAsync(a, s, ct);
            var action = held > 0 ? OptionSymbol.Parse(s) is null ? "SELL" : "SELL_TO_CLOSE" : OptionSymbol.Parse(s) is null ? "BUY_TO_COVER" : "BUY_TO_CLOSE";
            var plan = orders.Parse(new OrderInput([new OrderLegInput(s, action, quantity ?? Math.Abs(held))], type, price, duration: duration));
            return await orders.CheckedAsync(HttpMethod.Post, Path(a), a, plan, null, ct);
        }, ct);
    });

    private async Task<decimal> HeldAsync(AccountRef a, string symbol, CancellationToken ct) =>
        (await orders.HoldingsAsync(a, ct)).Where(h => h.Symbol == symbol).Sum(h => h.Quantity) is var q && q != 0 ? q : throw new ArgumentException($"There is no position in '{symbol}' in this account.");

    [McpServerTool(Name = "roll_option_position", Destructive = true)]
    [Description("Places a real order that closes an option position and opens the same position at another expiration or strike, as one combination.")]
    public Task<string> RollOptionPosition([Description("The option to roll, exactly as get_positions shows it.")] string symbol,
        [Description("net_debit (you pay), net_credit (you receive), net_zero or market.")] string order_type,
        [Description("Net price per share, always positive. Not for net_zero or market.")] decimal? price = null,
        [Description("New expiration like 2027-02-19. Unchanged if left out.")] string? new_expiration = null, [Description("New strike. Unchanged if left out.")] decimal? new_strike = null,
        [Description("Contracts to roll. All of them if left out.")] decimal? quantity = null, [Description("day or good_till_cancel.")] string duration = "day",
        [Description(AccountTools.AccountHelp)] string? account = null, [Description(KeyHelp)] string? idempotency_key = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        orders.RequirePermission();
        var current = OptionSymbol.Parse(ToolSupport.Symbol(symbol)) ?? throw new ArgumentException($"'{symbol}' is not an option.");
        if (new_strike <= 0) throw new ArgumentException("'new_strike' must be above 0.");
        var target = current with { Expiration = ToolSupport.ParseDay(new_expiration, "new_expiration") ?? current.Expiration, Strike = new_strike ?? current.Strike };
        if (target == current) throw new ArgumentException("Give a 'new_expiration' or a 'new_strike' that differs from the current one.");
        var a = await api.ResolveAccountAsync(account, ct);
        return await orders.SubmitAsync("roll", a, new { current = current.ToString(), target = target.ToString(), order_type, price, quantity, duration }, idempotency_key, async () =>
        {
            var held = await HeldAsync(a, current.ToString(), ct);
            var count = quantity ?? Math.Abs(held);
            var plan = orders.Parse(new OrderInput(
                [new OrderLegInput(current.ToString(), held > 0 ? "SELL_TO_CLOSE" : "BUY_TO_CLOSE", count), new OrderLegInput(target.ToString(), held > 0 ? "BUY_TO_OPEN" : "SELL_TO_OPEN", count)],
                order_type, price, duration: duration));
            return await orders.CheckedAsync(HttpMethod.Post, Path(a), a, plan, null, ct);
        }, ct);
    });
}
