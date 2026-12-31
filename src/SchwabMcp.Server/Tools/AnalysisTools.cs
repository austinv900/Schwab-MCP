using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;

namespace SchwabMcp.Server.Tools;

[McpServerToolType]
public sealed class AnalysisTools(SchwabApi api, MarketData market, TimeProvider time)
{
    [McpServerTool(Name = "list_studies", ReadOnly = true)]
    [Description("Every study with its inputs and outputs, and the fields that scan and alert conditions can use.")]
    public Task<string> ListStudies() => ToolSupport.Run(() => Task.FromResult<object?>(new
    {
        studies = Studies.All.Select(s => new
        {
            name = s.Name, description = s.Description, outputs = s.Outputs,
            usage = s.Inputs.Length == 0 ? s.Name : $"{s.Name}({string.Join(',', s.Inputs.Select(i => i.Default.ToString(System.Globalization.CultureInfo.InvariantCulture)))})",
            inputs = s.Inputs.Select(i => i.Name),
        }),
        condition_fields = Operand.FieldNames,
        condition_examples = (string[])["rsi(14) < 30", "price > sma(50)", "macd crosses above macd.signal", "volume > 1.5 * average_volume", "price > bollinger(20,2).upper"],
    }));

    [McpServerTool(Name = "calculate_studies", ReadOnly = true)]
    [Description("Technical studies on a stock, ETF or index, calculated here from Schwab's candles. Values can differ slightly from thinkorswim.")]
    public Task<string> CalculateStudies(string symbol, [Description("Up to 10, like rsi, sma(50), macd(12,26,9) or bollinger(20,2). See list_studies.")] string[] studies,
        [Description(MarketTools.IntervalHelp)] string interval = "1d", [Description("Most recent candles to return, 1-500.")] int bars = 20,
        [Description("ISO-8601 end. Defaults to now.")] string? to = null, [Description("Include trading before and after regular hours.")] bool extended_hours = false, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        ToolSupport.Limit(bars, 500, "bars");
        if (studies.Length is 0 or > 10) throw new ArgumentException("Give from 1 to 10 studies.");
        var calls = studies.Select(StudyCall.Parse).DistinctBy(c => c.Label).ToList();
        var s = ToolSupport.Symbol(symbol);
        var i = Interval.Parse(interval);
        var candles = await market.GetCandlesAsync(s, i, null, ToolSupport.ParseDate(to, "to"), Math.Min(5000, bars + calls.Max(c => c.Warmup)), extended_hours, ct);
        if (candles.Count == 0) throw new ArgumentException($"Schwab returned no candles for '{s}'.");
        var data = new StudyData(candles, i.BarsPerYear);
        var columns = calls.SelectMany(c => c.Study.Outputs.Zip(c.Run(data), (name, values) => (Name: c.Study.Outputs.Length == 1 ? c.Label : $"{c.Label}.{name}", Values: values))).ToList();
        var first = Math.Max(0, candles.Count - bars);
        return new
        {
            symbol = s,
            interval = i.Name,
            columns = (string[])["time", "close", .. columns.Select(c => c.Name)],
            rows = Enumerable.Range(first, candles.Count - first).Select(k => (object?[])[ToolSupport.CandleTime(candles[k], i), candles[k].Close, .. columns.Select(c => (object?)Round(c.Values[k]))]),
            note = columns.Any(c => c.Values[^1] is null) ? "Empty values mean there wasn't enough price history." : null,
        };
    });

    private static double? Round(double? v) => v is { } x ? Math.Round(x, 4) : null;

    [McpServerTool(Name = "get_volume_profile", ReadOnly = true)]
    [Description("How much volume traded at each price, with the busiest price and the range that holds 70% of the volume. Estimated from candles.")]
    public Task<string> GetVolumeProfile(string symbol, [Description(MarketTools.IntervalHelp)] string interval = "30m", [Description("Candles to include, 1-2000.")] int bars = 260,
        [Description("Price levels, 5-100.")] int levels = 24, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        ToolSupport.Limit(bars, 2000, "bars");
        if (levels is < 5 or > 100) throw new ArgumentException("'levels' must be from 5 to 100.");
        var s = ToolSupport.Symbol(symbol);
        var i = Interval.Parse(interval);
        var candles = await market.GetCandlesAsync(s, i, null, null, bars, false, ct);
        var p = VolumeProfile.From(candles, levels) ?? throw new ArgumentException($"There is no volume for '{s}' in this period.");
        return new
        {
            symbol = s, from = ToolSupport.CandleTime(candles[0], i), to = ToolSupport.CandleTime(candles[^1], i), last_close = candles[^1].Close,
            busiest_price = Math.Round(p.PointOfControl, 4), value_area_low = Math.Round(p.ValueLow, 4), value_area_high = Math.Round(p.ValueHigh, 4),
            columns = (string[])["from_price", "to_price", "volume"],
            levels = p.Levels.Select(l => new[] { Math.Round(l.Low, 4), Math.Round(l.High, 4), Math.Round(l.Volume) }),
        };
    });

    [McpServerTool(Name = "analyze_symbol", ReadOnly = true)]
    [Description("One overview of a stock, ETF or index: price, trend, momentum, volatility, volume, recent highs and lows, and key company figures. Facts only, no advice.")]
    public Task<string> AnalyzeSymbol(string symbol, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var s = ToolSupport.Symbol(symbol);
        if (OptionSymbol.Parse(s) is not null) throw new ArgumentException("Use analyze_option_strategy for options.");
        var quoteTask = market.GetQuoteAsync(s, ct);
        var candlesTask = market.GetCandlesAsync(s, Interval.Parse("1d"), null, null, 260, false, ct);
        var companyTask = MarketTools.FundamentalsAsync(api, [s], ct);
        await Task.WhenAll(quoteTask, candlesTask, companyTask);
        var (quote, candles) = (quoteTask.Result, candlesTask.Result);
        var company = companyTask.Result.GetValueOrDefault(s)?["fundamental"];
        var data = new StudyData(candles);
        double? Last(string study, int output = 0) => candles.Count == 0 ? null : StudyCall.Parse(study).Run(data)[output][^1];
        var price = (double?)quote.Price;
        double? From(double? level) => price is { } p && level is { } l && l != 0 ? Math.Round(100 * (p / l - 1), 2) : null;
        double? Since(int days) => candles.Count > days ? From((double)candles[^(days + 1)].Close) : null;
        object Average(int n) => new { value = Round(Last($"sma({n})")), price_vs_average_percent = From(Last($"sma({n})")) };
        var atr = Last("atr");
        return new
        {
            quote = quote.View(),
            change_percent = new { week = Since(5), month = Since(21), quarter = Since(63), year = Since(252) },
            trend = new { sma_20 = Average(20), sma_50 = Average(50), sma_200 = Average(200), adx = Round(Last("adx")) },
            momentum = new { rsi = Round(Last("rsi")), macd = Round(Last("macd")), macd_signal = Round(Last("macd", 1)), stochastic_k = Round(Last("stochastic")) },
            volatility = new { atr = Round(atr), atr_percent = price > 0 && atr is { } a ? Math.Round(100 * a / price.Value, 2) : (double?)null, historical_volatility_percent = Round(Last("historical_volatility")) },
            range = new { high_20_days = Last("donchian"), low_20_days = Last("donchian", 1), from_52_week_high_percent = From((double?)quote.Raw["quote"].Dec("52WeekHigh")), from_52_week_low_percent = From((double?)quote.Raw["quote"].Dec("52WeekLow")) },
            relative_volume = quote.AverageVolume is > 0 and var v ? Math.Round((quote.Volume ?? 0) / v, 2) : (decimal?)null,
            company = company is null ? null : new { market_cap = company.Dec("marketCap"), pe_ratio = company.Dec("peRatio"), eps = company.Dec("eps"), dividend_yield = company.Dec("dividendYield"), beta = company.Dec("beta") },
            note = candles.Count < 200 ? $"Only {candles.Count} daily candles were available, so some values are missing." : null,
        };
    });

    [McpServerTool(Name = "get_exposure", ReadOnly = true)]
    [Description("What the portfolio depends on: size and delta per underlying, total greeks, and delta weighted by beta against SPY.")]
    public Task<string> GetExposure([Description("Account id or last 4 digits. All accounts together if left out.")] string? account = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        IReadOnlyList<AccountRef> refs = account is null ? await api.GetAccountRefsAsync(ct) : [await api.ResolveAccountAsync(account, ct)];
        var details = await Task.WhenAll(refs.Select(a => api.GetAccountAsync(a, true, ct)));
        var total = details.Sum(d => d["currentBalances"].Dec("liquidationValue") ?? 0);
        var positions = details.SelectMany(d => d.Items("positions")).Select(Position.From).Where(p => p.Quantity != 0).ToList();
        var symbols = positions.Select(p => OptionSymbol.Normalize(p.Symbol)).Concat(positions.Select(p => p.Underlying)).Append("SPY").Distinct().ToArray();
        var quotes = await market.GetQuotesAsync(symbols, ct);
        var spy = quotes.Found.GetValueOrDefault("SPY")?.Price;
        var stocks = positions.Where(p => p.AssetType is "EQUITY" or "OPTION" or "COLLECTIVE_INVESTMENT").Select(p => p.Underlying).Distinct().ToArray();
        var betas = new Dictionary<string, decimal?>();
        foreach (var batch in stocks.Chunk(50))
            foreach (var (s, f) in await MarketTools.FundamentalsAsync(api, batch, ct)) betas[s] = f["fundamental"].Dec("beta");

        var unknown = new HashSet<string>();
        var rows = positions.GroupBy(p => p.Underlying).Select(g =>
        {
            decimal delta = 0, gamma = 0, theta = 0, vega = 0;
            var price = quotes.Found.GetValueOrDefault(g.Key)?.Price;
            foreach (var p in g)
            {
                if (p.AssetType != "OPTION") { delta += p.Quantity; continue; }
                var q = quotes.Found.GetValueOrDefault(OptionSymbol.Normalize(p.Symbol))?.Raw["quote"];
                if (q.Dec("delta") is not { } d) { unknown.Add(p.Symbol); continue; }
                var size = p.Quantity * p.Multiplier;
                delta += d * size;
                gamma += (q.Dec("gamma") ?? 0) * size;
                theta += (q.Dec("theta") ?? 0) * size;
                vega += (q.Dec("vega") ?? 0) * size;
                price ??= q.Dec("underlyingPrice");
            }
            var beta = betas.GetValueOrDefault(g.Key);
            var value = g.Sum(p => p.MarketValue ?? 0);
            // Funds and bonds have no quote here, so their market value stands in.
            var deltaValue = price is { } at ? delta * at : value;
            return (Symbol: g.Key, Value: value, Delta: delta, Gamma: gamma, Theta: theta, Vega: vega, DeltaValue: deltaValue, Beta: beta, Weighted: beta is { } b && spy > 0 ? deltaValue * b / spy : null);
        }).OrderByDescending(r => Math.Abs(r.DeltaValue)).ToList();
        decimal? Percent(decimal v) => total > 0 ? Math.Round(100 * v / total, 2) : null;
        return new
        {
            accounts = refs.Select(a => a.Masked),
            total_value = total,
            long_exposure = Math.Round(rows.Where(r => r.DeltaValue > 0).Sum(r => r.DeltaValue), 2),
            short_exposure = Math.Round(rows.Where(r => r.DeltaValue < 0).Sum(r => r.DeltaValue), 2),
            net_exposure_percent = Percent(rows.Sum(r => r.DeltaValue)),
            theta_per_day = Math.Round(rows.Sum(r => r.Theta), 2),
            vega = Math.Round(rows.Sum(r => r.Vega), 2),
            beta_weighted_delta_in_spy_shares = Math.Round(rows.Sum(r => r.Weighted ?? 0), 2),
            by_type = positions.GroupBy(p => p.AssetType).Select(g => new { type = g.Key, market_value = g.Sum(p => p.MarketValue ?? 0) }),
            by_underlying = rows.Select(r => new
            {
                symbol = r.Symbol, market_value = r.Value, delta_in_shares = Math.Round(r.Delta, 2), delta_value = Math.Round(r.DeltaValue, 2), percent_of_portfolio = Percent(r.DeltaValue),
                gamma = r.Gamma == 0 ? (decimal?)null : Math.Round(r.Gamma, 2), theta_per_day = r.Theta == 0 ? (decimal?)null : Math.Round(r.Theta, 2), vega = r.Vega == 0 ? (decimal?)null : Math.Round(r.Vega, 2), beta = r.Beta,
            }),
            without_greeks = unknown.Count > 0 ? unknown : null,
            without_beta = rows.Where(r => r.Beta is null).Select(r => r.Symbol).ToList() is { Count: > 0 } none ? none : null,
        };
    });

    [McpServerTool(Name = "get_performance", ReadOnly = true)]
    [Description("Realized profit and loss from closed trades: totals, win rate, average win and loss, dividends and fees, and results by symbol. Oldest purchases are matched first, so it can differ from Schwab's tax records.")]
    public Task<string> GetPerformance([Description(AccountTools.AccountHelp)] string? account = null, [Description("ISO-8601 start. Defaults to 30 days ago.")] string? from = null,
        [Description("ISO-8601 end. Defaults to now.")] string? to = null, [Description("How many closed trades to list, 0-200.")] int trades = 20, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        if (trades is < 0 or > 200) throw new ArgumentException("'trades' must be from 0 to 200.");
        var end = ToolSupport.ParseDate(to, "to") ?? time.GetUtcNow();
        var start = ToolSupport.ParseDate(from, "from") ?? end.AddDays(-30);
        if (start >= end) throw new ArgumentException("'from' must be before 'to'.");
        if (end - start > TimeSpan.FromDays(365)) throw new ArgumentException("The period can be at most one year.");
        var a = await api.ResolveAccountAsync(account, ct);
        // Reads a further year back for the purchases behind these sales. Schwab allows one year per request.
        var all = new List<JsonObject>();
        for (var (last, first) = (end, start.AddDays(-365)); last > first; last = last.AddDays(-364))
        {
            var since = last.AddDays(-364) > first ? last.AddDays(-364) : first;
            all.AddRange((await api.GetAsync($"/trader/v1/accounts/{a.Hash}/transactions", new Query { { "types", (string[])["TRADE", "RECEIVE_AND_DELIVER", "DIVIDEND_OR_INTEREST"] }, { "startDate", since }, { "endDate", last } }, ct) as JsonArray ?? []).OfType<JsonObject>());
        }
        var r = Performance.From(all.DistinctBy(t => t.Str("activityId") ?? t.ToJsonString()), start);
        List<ClosedTrade> wins = [.. r.Trades.Where(t => t.Profit > 0)], losses = [.. r.Trades.Where(t => t.Profit < 0)];
        var profit = r.Trades.Sum(t => t.Profit);
        return new
        {
            account = a.Masked, from = start, to = end,
            realized_profit = Math.Round(profit, 2), fees = Math.Round(r.Fees, 2), dividends_and_interest = Math.Round(r.Dividends, 2),
            net = Math.Round(profit - r.Fees + r.Dividends, 2),
            closed_trades = r.Trades.Count,
            win_rate_percent = r.Trades.Count > 0 ? Math.Round(100m * wins.Count / r.Trades.Count, 1) : (decimal?)null,
            average_win = wins.Count > 0 ? Math.Round(wins.Average(t => t.Profit), 2) : (decimal?)null,
            average_loss = losses.Count > 0 ? Math.Round(losses.Average(t => t.Profit), 2) : (decimal?)null,
            // Money won for each dollar lost.
            profit_factor = losses.Count > 0 ? Math.Round(wins.Sum(t => t.Profit) / -losses.Sum(t => t.Profit), 2) : (decimal?)null,
            by_underlying = r.Trades.GroupBy(t => OptionSymbol.Parse(t.Symbol)?.Root ?? t.Symbol).Select(g => new { symbol = g.Key, profit = Math.Round(g.Sum(t => t.Profit), 2), trades = g.Count() }).OrderByDescending(g => Math.Abs(g.profit)),
            trades = r.Trades.OrderByDescending(t => t.Closed).Take(trades).Select(t => new { symbol = t.Symbol, quantity = t.Quantity, opened = t.Opened, closed = t.Closed, profit = Math.Round(t.Profit, 2) }),
            unknown_cost = r.Unmatched.Count > 0 ? r.Unmatched : null,
            note = r.Unmatched.Count > 0 ? "These were opened more than a year before the period, so their profit is not included." : null,
        };
    });
}
