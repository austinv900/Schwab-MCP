using System.Text.Json.Nodes;
using SchwabMcp.Server.Analysis;

namespace SchwabMcp.Server.Api;

/// <summary>One quote, with the raw fields kept for anything less common.</summary>
public sealed record Quote(string Symbol, JsonObject Raw)
{
    private JsonNode? Q => Raw["quote"];
    public string AssetType => Raw.Str("assetMainType") ?? "UNKNOWN";
    public string? Description => Raw["reference"].Str("description");
    public decimal? Bid => Q.Dec("bidPrice");
    public decimal? Ask => Q.Dec("askPrice");
    public decimal? Last => Q.Dec("lastPrice");
    public decimal? Mark => Q.Dec("mark") ?? (Bid is { } b && Ask is { } a ? (a + b) / 2 : null);
    public decimal? PreviousClose => Q.Dec("closePrice");
    public decimal? Change => Q.Dec("netChange");
    public decimal? PercentChange => Q.Dec("netPercentChange") ?? Q.Dec("futurePercentChange");
    public decimal? Volume => Q.Dec("totalVolume");
    public decimal? AverageVolume => Raw["fundamental"].Dec("avg10DaysVolume");
    public decimal? Price => Last is > 0 ? Last : Mark is > 0 ? Mark : PreviousClose;

    public object View()
    {
        var f = Raw["fundamental"];
        var option = AssetType == "OPTION";
        return new
        {
            symbol = Symbol,
            type = AssetType,
            description = Description,
            last = Last,
            bid = Bid,
            ask = Ask,
            mark = Mark,
            bid_size = Q.Dec("bidSize"),
            ask_size = Q.Dec("askSize"),
            change = Change,
            percent_change = PercentChange,
            open = Q.Dec("openPrice"),
            high = Q.Dec("highPrice"),
            low = Q.Dec("lowPrice"),
            previous_close = PreviousClose,
            volume = Volume,
            average_volume = AverageVolume,
            week_52_high = Q.Dec("52WeekHigh"),
            week_52_low = Q.Dec("52WeekLow"),
            pe_ratio = f.Dec("peRatio"),
            eps = f.Dec("eps"),
            dividend_yield = f.Dec("divYield"),
            implied_volatility = option ? Q.Dec("volatility") : null,
            delta = Q.Dec("delta"),
            gamma = Q.Dec("gamma"),
            theta = Q.Dec("theta"),
            vega = Q.Dec("vega"),
            rho = Q.Dec("rho"),
            open_interest = Q.Dec("openInterest"),
            underlying_price = Q.Dec("underlyingPrice"),
            time = Q.Millis("tradeTime") ?? Q.Millis("quoteTime"),
            realtime = Raw.Flag("realtime"),
            status = Q.Str("securityStatus") is { } s && s != "Normal" ? s : null,
        };
    }
}

public sealed record QuoteSet(IReadOnlyDictionary<string, Quote> Found, IReadOnlyList<string> Missing)
{
    public Quote Require(string symbol) => Found.GetValueOrDefault(symbol) ?? throw new ArgumentException($"Schwab has no quote for '{symbol}'.");
}

public sealed record Interval(string Name, string FrequencyType, int Frequency, int Minutes, int CombineTo = 0)
{
    public static readonly Interval[] All =
    [
        new("1m", "minute", 1, 1), new("5m", "minute", 5, 5), new("10m", "minute", 10, 10), new("15m", "minute", 15, 15), new("30m", "minute", 30, 30),
        new("1h", "minute", 30, 60, 60), new("2h", "minute", 30, 120, 120), new("4h", "minute", 30, 240, 240),
        new("1d", "daily", 1, 1440), new("1w", "weekly", 1, 10_080), new("1mo", "monthly", 1, 43_200),
    ];

    public bool Intraday => FrequencyType == "minute";
    /// <summary>For annualizing: 252 trading days of 390 minutes.</summary>
    public double BarsPerYear => FrequencyType switch { "daily" => 252, "weekly" => 52, "monthly" => 12, _ => 252 * 390.0 / Minutes };
    public static Interval Parse(string text) => All.FirstOrDefault(i => i.Name.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"'{text}' is not a valid interval. Use one of: {string.Join(", ", All.Select(i => i.Name))}.");

    /// <summary>How far back to ask for this many candles, allowing for nights, weekends and holidays.</summary>
    public TimeSpan Reach(int bars) => Intraday
        ? TimeSpan.FromDays(Math.Ceiling(bars / Math.Max(1, Math.Floor(390.0 / Minutes))) * 1.6 + 5)
        : TimeSpan.FromMinutes((double)Minutes * bars * (FrequencyType == "daily" ? 1.5 : 1.05)) + TimeSpan.FromDays(10);
}

/// <summary>Quotes and candles in one shape for every tool that needs them.</summary>
public sealed class MarketData(SchwabApi api, TimeProvider time)
{
    private const int QuotesPerRequest = 100;

    public async Task<QuoteSet> GetQuotesAsync(IEnumerable<string> symbols, CancellationToken ct)
    {
        var wanted = symbols.Distinct().ToList();
        var found = new Dictionary<string, Quote>();
        foreach (var batch in wanted.Chunk(QuotesPerRequest))
        {
            var json = await api.GetAsync("/marketdata/v1/quotes", new Query { { "symbols", batch }, { "fields", "quote,fundamental,reference" } }, ct);
            foreach (var s in batch)
                if (json is JsonObject o && o[s] is JsonObject q) found[s] = new Quote(s, q);
        }
        return new QuoteSet(found, [.. wanted.Where(s => !found.ContainsKey(s))]);
    }

    public async Task<Quote> GetQuoteAsync(string symbol, CancellationToken ct) => (await GetQuotesAsync([symbol], ct)).Require(symbol);

    public async Task<List<Candle>> GetCandlesAsync(string symbol, Interval interval, DateTimeOffset? from, DateTimeOffset? to, int bars, bool extendedHours, CancellationToken ct)
    {
        if (OptionSymbol.Parse(symbol) is not null) throw new ArgumentException("Schwab's API has no price history for options.");
        if (symbol.StartsWith('/')) throw new ArgumentException("Schwab's price history doesn't cover futures. Use get_futures_chart instead.");
        var end = to ?? time.GetUtcNow();
        var start = from ?? end - interval.Reach(bars);
        if (start >= end) throw new ArgumentException("'from' must be before 'to'.");
        var json = await api.GetAsync("/marketdata/v1/pricehistory", new Query
        {
            { "symbol", symbol }, { "periodType", interval.Intraday ? "day" : "year" }, { "period", interval.Intraday ? 1 : 20 },
            { "frequencyType", interval.FrequencyType }, { "frequency", interval.Frequency },
            { "startDate", start.ToUnixTimeMilliseconds() }, { "endDate", end.ToUnixTimeMilliseconds() }, { "needExtendedHoursData", extendedHours },
        }, ct);
        var candles = json.Items("candles")
            .Where(c => c.Millis("datetime") is not null && c.Dec("close") is not null)
            .Select(c => new Candle(c.Millis("datetime")!.Value, c.Dec("open") ?? c.Dec("close")!.Value, c.Dec("high") ?? c.Dec("close")!.Value,
                c.Dec("low") ?? c.Dec("close")!.Value, c.Dec("close")!.Value, c.Dec("volume") ?? 0))
            .OrderBy(c => c.Time).ToList();
        if (interval.CombineTo > 0) candles = Candle.Combine(candles, interval.CombineTo);
        return candles.Count > bars ? candles[^bars..] : candles;
    }
}
