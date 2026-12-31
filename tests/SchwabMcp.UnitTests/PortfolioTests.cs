using System.Text.Json.Nodes;
using SchwabMcp.Server.Analysis;

namespace SchwabMcp.UnitTests;

public sealed class PortfolioTests
{
    private static JsonObject Trade(int day, string symbol, decimal amount, decimal price, string effect, string type = "EQUITY", decimal fee = 0, string kind = "TRADE") => new()
    {
        ["type"] = kind, ["time"] = $"2026-06-{day:00}T15:00:00+0000",
        ["transferItems"] = new JsonArray(
            new JsonObject { ["instrument"] = new JsonObject { ["assetType"] = "CURRENCY", ["symbol"] = "CURRENCY_USD" }, ["cost"] = -fee, ["feeType"] = "COMMISSION" },
            new JsonObject { ["instrument"] = new JsonObject { ["assetType"] = type, ["symbol"] = symbol }, ["amount"] = amount, ["price"] = price, ["cost"] = -amount * price * (type == "OPTION" ? 100 : 1), ["positionEffect"] = effect }),
    };
    private static DateTimeOffset June(int day) => new(2026, 6, day, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Oldest_purchases_are_sold_first()
    {
        var r = Performance.From([Trade(3, "A", -15, 30, "CLOSING", fee: 1), Trade(1, "A", 10, 10, "OPENING", fee: 2), Trade(2, "A", 10, 20, "OPENING")], June(1));
        Assert.Equal([200m, 50m], r.Trades.Select(t => t.Profit));
        Assert.Equal((3m, 0), (r.Fees, r.Unmatched.Count));
        Assert.Equal((June(1).AddHours(15), 10m), (r.Trades[0].Opened, r.Trades[0].Quantity));
    }

    [Fact]
    public void Short_positions_and_options()
    {
        const string put = "A     260619P00100000";
        var r = Performance.From([Trade(1, "B", -10, 50, "OPENING"), Trade(2, "B", 10, 40, "CLOSING"), Trade(1, put, -2, 1.5m, "OPENING", "OPTION"), Trade(5, put, 2, 0, "CLOSING", "OPTION", kind: "RECEIVE_AND_DELIVER")], June(1));
        Assert.Equal([("B", 100m), (put, 300m)], r.Trades.Select(t => (t.Symbol, t.Profit)));
    }

    [Fact]
    public void Only_sales_in_the_period_count_but_earlier_purchases_are_used()
    {
        var dividend = new JsonObject { ["type"] = "DIVIDEND_OR_INTEREST", ["time"] = "2026-06-12T00:00:00+0000", ["netAmount"] = 7.5m };
        var r = Performance.From([Trade(1, "A", 10, 10, "OPENING", fee: 5), Trade(2, "A", -5, 99, "CLOSING"), Trade(11, "A", -5, 12, "CLOSING"), Trade(12, "Z", -1, 5, "CLOSING"), dividend], June(10));
        Assert.Equal(10m, Assert.Single(r.Trades).Profit);
        Assert.Equal((0m, 7.5m, "Z"), (r.Fees, r.Dividends, Assert.Single(r.Unmatched)));
    }

    [Fact]
    public void Share_transfers_are_not_trades() =>
        Assert.Empty(Performance.From([Trade(1, "A", 10, 0, "OPENING", kind: "RECEIVE_AND_DELIVER"), Trade(2, "A", -10, 50, "CLOSING")], June(1)).Trades);

    [Fact]
    public void Volume_profile_finds_the_busiest_prices()
    {
        Candle At(decimal low, decimal high, decimal volume) => new(DateTimeOffset.UnixEpoch, low, high, low, high, volume);
        var p = VolumeProfile.From([At(100, 110, 100), At(104, 106, 1000), At(110, 110, 50), At(100, 100, 0)], 10)!;
        Assert.Equal(1150, p.Levels.Sum(l => l.Volume), 6);
        Assert.Equal(10, p.Levels.Count);
        Assert.InRange(p.PointOfControl, 104, 106);
        Assert.Equal((104m, 106m), (p.ValueLow, p.ValueHigh));
        Assert.Null(VolumeProfile.From([At(1, 2, 0)], 10));
        Assert.Equal(5, VolumeProfile.From([At(5, 5, 10)], 10)!.PointOfControl);
    }
}
