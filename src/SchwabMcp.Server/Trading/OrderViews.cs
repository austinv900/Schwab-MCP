using System.Text.Json.Nodes;
using SchwabMcp.Server.Api;

namespace SchwabMcp.Server.Trading;

public static class OrderViews
{
    public static bool IsOpen(string? status) => status is not (null or "FILLED" or "CANCELED" or "REJECTED" or "EXPIRED" or "REPLACED");

    public static object View(JsonObject o) => new
    {
        order_id = o.Str("orderId"),
        account = o.Str("accountNumber") is { } a ? JsonShaping.Mask(a) : null,
        status = o.Str("status"),
        status_detail = o.Str("statusDescription"),
        strategy = o.Str("orderStrategyType") is { } s && s != "SINGLE" ? s : null,
        type = o.Str("orderType"),
        legs = o.Items("orderLegCollection").Select(l => new
        {
            symbol = l["instrument"].Str("symbol"), action = l.Str("instruction"), quantity = l.Dec("quantity"), description = l["instrument"].Str("description"),
        }).ToList() is { Count: > 0 } legs ? legs : null,
        quantity = o.Dec("quantity"),
        filled = o.Dec("filledQuantity"),
        remaining = o.Dec("remainingQuantity"),
        price = o.Dec("price"),
        stop_price = o.Dec("stopPrice"),
        trail = o.Dec("stopPriceOffset"),
        average_fill_price = AverageFill(o),
        duration = o.Str("duration"),
        session = o.Str("session"),
        entered = o.Str("enteredTime"),
        closed = o.Str("closeTime"),
        can_cancel = o.Flag("cancelable"),
        related_orders = o.Items("childOrderStrategies").Concat(o.Items("replacingOrderCollection")).Select(View).ToList() is { Count: > 0 } children ? children : null,
    };

    /// <summary>Only for one leg: with several, each leg has its own price and an average would mean nothing.</summary>
    private static decimal? AverageFill(JsonObject o)
    {
        if (o.Items("orderLegCollection").Count() != 1) return null;
        var fills = o.Items("orderActivityCollection").SelectMany(a => a.Items("executionLegs")).Select(e => (Price: e.Dec("price") ?? 0, Quantity: e.Dec("quantity") ?? 0)).Where(f => f.Quantity > 0).ToList();
        return fills.Count == 0 ? null : Math.Round(fills.Sum(f => f.Price * f.Quantity) / fills.Sum(f => f.Quantity), 4);
    }
}
