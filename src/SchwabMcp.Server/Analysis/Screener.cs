using System.ComponentModel;
using System.Text.Json.Nodes;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Storage;
using SchwabMcp.Server.Tools;

namespace SchwabMcp.Server.Analysis;

public sealed record ScanDefinition(
    [property: Description("Every condition must be true, such as 'rsi(14) < 30', 'price > sma(200)', 'macd crosses above macd.signal', 'relative_volume > 2' or 'volume > 1.5 * average_volume'. Company figures such as pe_ratio and market_cap also work.")] string[] conditions,
    [property: Description("Symbols to scan. Give this, 'watchlist' or 'movers_index'.")] string[]? symbols = null,
    [property: Description("Scan a saved watchlist.")] string? watchlist = null,
    [property: Description("Scan today's most active symbols in an index, such as $SPX, NASDAQ or EQUITY_ALL.")] string? movers_index = null,
    [property: Description("Candles that studies use: 1m to 1mo.")] string interval = "1d",
    [property: Description("Sort by any field or study, such as percent_change or rsi(14).")] string? sort_by = null,
    [property: Description("Highest first.")] bool descending = true,
    [property: Description("1-100.")] int limit = 25);

public sealed record ScanMatch(string Symbol, Quote Quote, IReadOnlyDictionary<string, double?> Values);
public sealed record ScanResult(int Scanned, IReadOnlyList<ScanMatch> Matches, IReadOnlyList<string> Skipped, IReadOnlyList<string> Unchecked);

/// <summary>Loads only the data that conditions need, and tests them.</summary>
public sealed class Screener(SchwabApi api, MarketData market, UserData data)
{
    private const int MaxSymbols = 200, MaxHistories = 60;

    public static List<Condition> Conditions(string[]? texts)
    {
        if (texts is not { Length: >= 1 and <= 10 }) throw new ArgumentException("Give from 1 to 10 conditions.");
        return [.. texts.Select(Condition.Parse)];
    }

    /// <summary>Checks everything about a scan that can be checked without running it.</summary>
    public static (List<Condition> Conditions, Interval Interval, Operand? Sort) Check(ScanDefinition scan)
    {
        ToolSupport.Limit(scan.limit, 100);
        if (new object?[] { scan.symbols, scan.watchlist, scan.movers_index }.Count(x => x is not null) != 1) throw new ArgumentException("Give exactly one of 'symbols', 'watchlist' and 'movers_index'.");
        if (scan.symbols is not null) ToolSupport.Symbols(scan.symbols, MaxSymbols);
        return (Conditions(scan.conditions), Interval.Parse(scan.interval), string.IsNullOrWhiteSpace(scan.sort_by) ? null : Operand.Parse(scan.sort_by));
    }

    public async Task<StudyData> CandlesAsync(string symbol, Interval interval, int warmup, CancellationToken ct) =>
        new(await market.GetCandlesAsync(symbol, interval, null, null, Math.Min(2000, warmup + 5), false, ct), interval.BarsPerYear);

    public async Task<ScanResult> RunAsync(ScanDefinition scan, CancellationToken ct)
    {
        var (conditions, interval, sort) = Check(scan);
        var symbols = scan.symbols is not null ? ToolSupport.Symbols(scan.symbols, MaxSymbols)
            : scan.watchlist is not null ? (data.Watchlist(scan.watchlist.Trim()) ?? throw new ArgumentException($"There is no watchlist called '{scan.watchlist}'.")).Symbols
            : (await MarketTools.MoversAsync(api, scan.movers_index!, "volume", ct)).Select(m => m.Str("symbol")).OfType<string>().Distinct().ToArray();

        var quotes = await market.GetQuotesAsync(symbols, ct);
        var skipped = quotes.Missing.ToHashSet();
        var left = quotes.Found.Values.Select(q => new Snapshot(q)).ToList();
        List<Snapshot> Keep(List<Snapshot> from, IEnumerable<Condition> tests)
        {
            var all = tests.ToList();
            return [.. from.Where(s =>
            {
                var results = all.Select(c => c.Test(s)).ToList();
                // A definite no needs no comment, but a symbol dropped for lack of data does.
                if (!results.Contains(false) && results.Contains(null)) skipped.Add(s.Quote.Symbol);
                return results.All(r => r is true);
            })];
        }

        // Cheapest first: one request covers every quote, but each symbol needs its own request for candles.
        left = Keep(left, conditions.Where(c => c is { NeedsCandles: false, NeedsFundamentals: false }));
        if ((conditions.Any(c => c.NeedsFundamentals) || sort?.NeedsFundamentals is true) && left.Count > 0)
        {
            var figures = new Dictionary<string, JsonObject>();
            foreach (var batch in left.Select(s => s.Quote.Symbol).Chunk(50))
                foreach (var (symbol, f) in await MarketTools.FundamentalsAsync(api, batch, ct)) figures[symbol] = f;
            left = Keep([.. left.Select(s => s with { Fundamentals = figures.GetValueOrDefault(s.Quote.Symbol)?["fundamental"] })], conditions.Where(c => c is { NeedsFundamentals: true, NeedsCandles: false }));
        }
        List<string> tooMany = [];
        if (conditions.Any(c => c.NeedsCandles) || sort?.NeedsCandles is true)
        {
            tooMany = [.. left.Skip(MaxHistories).Select(s => s.Quote.Symbol)];
            var warmup = Math.Max(conditions.Max(c => c.Warmup), sort?.Warmup ?? 0);
            var loaded = new List<Snapshot>();
            foreach (var batch in left.Take(MaxHistories).Chunk(6))
                loaded.AddRange(await Task.WhenAll(batch.Select(async s => s with { Candles = await CandlesAsync(s.Quote.Symbol, interval, warmup, ct) })));
            left = Keep(loaded, conditions.Where(c => c.NeedsCandles));
        }

        var shown = conditions.SelectMany(c => new[] { c.Left, c.Right }).Append(sort).OfType<Operand>().Where(o => o.Field is not null || o.Study is not null).DistinctBy(o => o.ToString()).ToList();
        var matches = left.Select(s => (Snapshot: s, Key: sort?.Value(s))).OrderBy(m => m.Key is null).ThenBy(m => scan.descending ? -m.Key : m.Key)
            .Select(m => new ScanMatch(m.Snapshot.Quote.Symbol, m.Snapshot.Quote, shown.ToDictionary(o => o.ToString(), o => o.Value(m.Snapshot) is { } v ? Math.Round(v, 4) : (double?)null))).ToList();
        return new ScanResult(symbols.Length, matches, [.. skipped.Order()], tooMany);
    }
}
