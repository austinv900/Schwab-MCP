using System.ComponentModel;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Trading;

namespace SchwabMcp.Server.Tools;

/// <summary>Looking at orders, which needs no trading permission.</summary>
[McpServerToolType]
public sealed class OrderTools(SchwabApi api, OrderService orders, TimeProvider time)
{
    [McpServerTool(Name = "list_orders", ReadOnly = true)]
    [Description("Orders, newest first. Covers the last 7 days, or 6 months for open orders, unless dates are given.")]
    public Task<string> ListOrders([Description("Account id or last 4 digits. All accounts if left out.")] string? account = null,
        [Description("open, filled, canceled, rejected, expired or all.")] string status = "all",
        [Description("ISO-8601 start.")] string? from = null, [Description("ISO-8601 end. Defaults to now.")] string? to = null,
        [Description("1-500.")] int limit = 100, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        ToolSupport.Limit(limit, 500);
        var wanted = ToolSupport.Choice(status, "status", "OPEN", "FILLED", "CANCELED", "REJECTED", "EXPIRED", "ALL");
        var end = ToolSupport.ParseDate(to, "to") ?? time.GetUtcNow().AddMinutes(1);
        var start = ToolSupport.ParseDate(from, "from") ?? end.AddDays(wanted == "OPEN" ? -190 : -7);
        if (start > end) throw new ArgumentException("'from' must be before 'to'.");
        if (end - start > TimeSpan.FromDays(365)) throw new ArgumentException("Schwab allows at most one year at a time. Use a shorter range.");
        var a = account is null ? null : await api.ResolveAccountAsync(account, ct);
        var all = (await orders.OrdersAsync(a?.Hash, start, end, ct))
            .Where(o => wanted switch
            {
                "ALL" => true,
                // The exits of a filled order are open orders too.
                "OPEN" => OrderViews.IsOpen(o.Str("status")) || o.Items("childOrderStrategies").Any(HasOpen),
                _ => o.Str("status") == wanted,
            })
            .OrderByDescending(o => o.Str("enteredTime"), StringComparer.Ordinal).ToList();
        return new { from = start, to = end, total = all.Count, orders = all.Take(limit).Select(OrderViews.View) };
    });

    private static bool HasOpen(System.Text.Json.Nodes.JsonObject o) => OrderViews.IsOpen(o.Str("status")) || o.Items("childOrderStrategies").Any(HasOpen);

    [McpServerTool(Name = "get_order", ReadOnly = true)]
    [Description("The current state of one order, with fills.")]
    public Task<string> GetOrder(string order_id, [Description(AccountTools.AccountHelp)] string? account = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var id = ToolSupport.Id(order_id, "order_id");
        return OrderViews.View(await orders.OrderAsync(await api.ResolveAccountAsync(account, ct), id, ct));
    });
}
