using System.Text.Json.Nodes;

namespace SchwabMcp.Server.Api;

/// <summary>One holding. Quantity is negative for short positions.</summary>
public sealed record Position(string Symbol, string Underlying, string AssetType, string? Description, decimal Quantity, decimal? AveragePrice,
    decimal? MarketValue, decimal? ProfitToday, decimal? ProfitTodayPercent, decimal? ProfitOpen, decimal? Maintenance)
{
    public decimal Multiplier => AssetType == "OPTION" ? 100 : 1;

    public static Position From(JsonObject p)
    {
        var instrument = p["instrument"];
        var symbol = instrument.Str("symbol") ?? "";
        var quantity = (p.Dec("longQuantity") ?? 0) - (p.Dec("shortQuantity") ?? 0);
        return new Position(symbol, instrument.Str("underlyingSymbol") ?? symbol, instrument.Str("assetType") ?? "UNKNOWN", instrument.Str("description"),
            quantity, p.Dec("averagePrice"), p.Dec("marketValue"), p.Dec("currentDayProfitLoss"), p.Dec("currentDayProfitLossPercentage"),
            quantity < 0 ? p.Dec("shortOpenProfitLoss") : p.Dec("longOpenProfitLoss"), p.Dec("maintenanceRequirement"));
    }

    public object View() => new
    {
        symbol = Symbol,
        underlying = Underlying == Symbol ? null : Underlying,
        type = AssetType,
        description = Description,
        quantity = Quantity,
        average_price = AveragePrice,
        market_value = MarketValue,
        profit_today = ProfitToday,
        profit_today_percent = ProfitTodayPercent,
        profit_open = ProfitOpen,
        maintenance_requirement = Maintenance,
    };
}
