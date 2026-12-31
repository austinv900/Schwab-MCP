using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;

namespace SchwabMcp.Server.Tools;

[McpServerToolType]
public sealed class MarketTools(SchwabApi api, MarketData market, TimeProvider time)
{
    internal const string IntervalHelp = "1m, 5m, 10m, 15m, 30m, 1h, 2h, 4h, 1d, 1w or 1mo.";
    internal const string SymbolHelp = "Stocks: AAPL. Indexes: $SPX. Futures: /ES. Options: 'AAPL  270115C00200000' or .AAPL270115C200.";

    [McpServerTool(Name = "get_quotes", ReadOnly = true)]
    [Description("Current prices for up to 100 symbols. Options include greeks and implied volatility.")]
    public Task<string> GetQuotes([Description(SymbolHelp)] string[] symbols,
        [Description("Return every field Schwab sends instead of the usual ones.")] bool all_fields = false, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var quotes = await market.GetQuotesAsync(ToolSupport.Symbols(symbols, 100), ct);
        return new
        {
            quotes = quotes.Found.Values.Select(q => all_fields ? ToolSupport.Pruned(q.Raw) : q.View()),
            not_found = quotes.Missing.Count > 0 ? quotes.Missing : null,
        };
    });

    [McpServerTool(Name = "get_price_history", ReadOnly = true)]
    [Description("Price candles for a stock, ETF or index, oldest first. Minute candles only go back a few weeks to months. Not available for options or futures.")]
    public Task<string> GetPriceHistory(string symbol, [Description(IntervalHelp)] string interval = "1d",
        [Description("ISO-8601 start. Defaults to far enough back for 'bars'.")] string? from = null, [Description("ISO-8601 end. Defaults to now.")] string? to = null,
        [Description("Most recent candles to return, 1-2000.")] int bars = 100, [Description("Include trading before and after regular hours.")] bool extended_hours = false,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        ToolSupport.Limit(bars, 2000, "bars");
        var s = ToolSupport.Symbol(symbol);
        var i = Interval.Parse(interval);
        var candles = await market.GetCandlesAsync(s, i, ToolSupport.ParseDate(from, "from"), ToolSupport.ParseDate(to, "to"), bars, extended_hours, ct);
        return new
        {
            symbol = s,
            interval = i.Name,
            count = candles.Count,
            columns = (string[])["time", "open", "high", "low", "close", "volume"],
            candles = candles.Select(c => new object[] { ToolSupport.CandleTime(c, i), c.Open, c.High, c.Low, c.Close, c.Volume }),
            note = candles.Count == 0 ? "Schwab returned no candles. Check the symbol and the dates." : null,
        };
    });

    [McpServerTool(Name = "get_movers", ReadOnly = true)]
    [Description("The most active or most changed symbols in an index or exchange. Empty outside market hours.")]
    public Task<string> GetMovers([Description("$SPX, $DJI, $COMPX, NYSE, NASDAQ, OTCBB, INDEX_ALL, EQUITY_ALL, OPTION_ALL, OPTION_PUT or OPTION_CALL.")] string index = "$SPX",
        [Description("volume, trades, up (biggest gains) or down (biggest losses).")] string sort = "volume", CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var movers = await MoversAsync(api, index, sort, ct);
        return new
        {
            index = MoverIndex(index),
            movers = movers.Select(m => new
            {
                symbol = m.Str("symbol"), description = m.Str("description"), last = m.Dec("lastPrice"), change = m.Dec("netChange"),
                percent_change = m.Dec("netPercentChange") is { } p ? Math.Round(p * 100, 2) : (decimal?)null,
                volume = m.Dec("volume"), trades = m.Dec("trades"), share_of_market_volume = m.Dec("marketShare"),
            }),
            note = movers.Count == 0 ? "No movers. Schwab only fills this list during market hours." : null,
        };
    });

    private static string MoverIndex(string index) => ToolSupport.Choice(index, "index",
        "$SPX", "$DJI", "$COMPX", "NYSE", "NASDAQ", "OTCBB", "INDEX_ALL", "EQUITY_ALL", "OPTION_ALL", "OPTION_PUT", "OPTION_CALL");

    internal static async Task<List<JsonObject>> MoversAsync(SchwabApi api, string index, string sort, CancellationToken ct)
    {
        var name = MoverIndex(index);
        var order = ToolSupport.Choice(sort, "sort", "VOLUME", "TRADES", "UP", "DOWN");
        var json = await api.GetAsync($"/marketdata/v1/movers/{Uri.EscapeDataString(name)}",
            new Query { { "sort", order switch { "UP" => "PERCENT_CHANGE_UP", "DOWN" => "PERCENT_CHANGE_DOWN", _ => order } }, { "frequency", 0 } }, ct);
        // Schwab has been seen to ignore the sort, so it is applied again here.
        return [.. json.Items("screeners").OrderByDescending(m => order switch
        {
            "UP" => m.Dec("netPercentChange"), "DOWN" => -m.Dec("netPercentChange"), "TRADES" => m.Dec("trades"), _ => m.Dec("volume"),
        } ?? decimal.MinValue)];
    }

    [McpServerTool(Name = "get_market_hours", ReadOnly = true)]
    [Description("Whether markets are open on a day, and their session times.")]
    public Task<string> GetMarketHours([Description("equity, option, future or bond. All of them if left out.")] string[]? markets = null,
        [Description("A date like 2027-01-31, from a week ago up to a year ahead. Today if left out.")] string? date = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        string[] known = ["equity", "option", "future", "bond"];
        var chosen = markets is { Length: > 0 } ? markets.Select(m => ToolSupport.Choice(m, "market", known)).Distinct().ToArray() : known;
        var today = MarketTime.Day(time.GetUtcNow());
        var day = ToolSupport.ParseDay(date, "date") ?? today;
        if (day < today.AddDays(-7) || day > today.AddYears(1)) throw new ArgumentException("'date' must be from a week ago up to a year ahead.");
        var json = await api.GetAsync("/marketdata/v1/markets", new Query { { "markets", chosen }, { "date", day } }, ct);
        return new
        {
            date = day,
            now_in_new_york = MarketTime.Local(time.GetUtcNow()),
            // Each market holds one entry per product, under names that vary (EQ or equity).
            markets = chosen.Select(m => (Name: m, Product: (json[m] as JsonObject)?.Select(p => p.Value).OfType<JsonObject>().FirstOrDefault()))
                .Select(m => new { market = m.Name, open_that_day = m.Product.Flag("isOpen") ?? false, sessions = m.Product?["sessionHours"] is { } s ? ToolSupport.Pruned(s) : null }),
        };
    });

    [McpServerTool(Name = "search_instruments", ReadOnly = true)]
    [Description("Finds symbols by name or by part of the symbol.")]
    public Task<string> SearchInstruments([Description("What to look for.")] string query,
        [Description("description (words in the company name), symbol (exact symbols, separated by commas), symbol_regex or description_regex. A regex has to match the whole text, such as 'APP.*'.")] string search_by = "description",
        [Description("1-200.")] int limit = 50, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        ToolSupport.Limit(limit, 200);
        if (string.IsNullOrWhiteSpace(query) || query.Length > 200) throw new ArgumentException("'query' must be from 1 to 200 characters.");
        var projection = ToolSupport.Choice(search_by, "search_by", "SYMBOL", "SYMBOL_REGEX", "DESCRIPTION", "DESCRIPTION_REGEX") switch
        {
            "SYMBOL" => "symbol-search", "SYMBOL_REGEX" => "symbol-regex", "DESCRIPTION" => "desc-search", _ => "desc-regex",
        };
        var text = projection.StartsWith("symbol", StringComparison.Ordinal) ? query.Trim().ToUpperInvariant() : query.Trim();
        if (projection.EndsWith("regex", StringComparison.Ordinal) && text.Length < 4) throw new ArgumentException("Schwab needs at least 4 characters in a regex.");
        var json = await api.GetAsync("/marketdata/v1/instruments", new Query { { "symbol", text }, { "projection", projection } }, ct);
        var all = json.Items("instruments").ToList();
        return new
        {
            total = all.Count,
            instruments = all.Take(limit).Select(i => new { symbol = i.Str("symbol"), description = i.Str("description"), type = i.Str("assetType"), exchange = i.Str("exchange") }),
        };
    });

    [McpServerTool(Name = "get_fundamentals", ReadOnly = true)]
    [Description("Valuation, margins, growth, dividends and other company figures for up to 50 symbols. A 0 often means Schwab has no figure.")]
    public Task<string> GetFundamentals(string[] symbols, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var wanted = ToolSupport.Symbols(symbols, 50);
        var found = await FundamentalsAsync(api, wanted, ct);
        return new
        {
            companies = found.Select(f => new { symbol = f.Key, description = f.Value.Str("description"), exchange = f.Value.Str("exchange"), fundamentals = ToolSupport.Pruned(f.Value["fundamental"]) }),
            not_found = wanted.Where(w => !found.ContainsKey(w)).ToArray() is { Length: > 0 } missing ? missing : null,
        };
    });

    internal static async Task<Dictionary<string, JsonObject>> FundamentalsAsync(SchwabApi api, string[] symbols, CancellationToken ct) =>
        (await api.GetAsync("/marketdata/v1/instruments", new Query { { "symbol", symbols }, { "projection", "fundamental" } }, ct))
        .Items("instruments").Where(i => i.Str("symbol") is not null).DistinctBy(i => i.Str("symbol")).ToDictionary(i => i.Str("symbol")!);
}
