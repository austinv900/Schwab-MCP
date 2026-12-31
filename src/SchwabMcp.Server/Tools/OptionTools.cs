using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;

namespace SchwabMcp.Server.Tools;

public sealed record StrategyLeg(
    [property: Description("Option symbol, or a stock symbol for shares.")] string symbol,
    [property: Description("Contracts or shares. Negative for sold.")] decimal quantity,
    [property: Description("Price per share paid or received. The current mid price if left out.")] decimal? price = null);

[McpServerToolType]
public sealed class OptionTools(SchwabApi api, MarketData market, TimeProvider time)
{
    private static readonly HashSet<string> EuropeanRoots = ["SPX", "SPXW", "XSP", "NDX", "NDXP", "RUT", "RUTW", "VIX", "VIXW", "DJX"];
    private DateOnly Today => MarketTime.Day(time.GetUtcNow());

    [McpServerTool(Name = "get_option_expirations", ReadOnly = true)]
    [Description("Every expiration date with listed options for a symbol.")]
    public Task<string> GetOptionExpirations(string symbol, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var s = ToolSupport.Symbol(symbol);
        var json = await api.GetAsync("/marketdata/v1/expirationchain", new Query { { "symbol", s } }, ct);
        var list = json.Items("expirationList").ToList();
        if (list.Count == 0) throw new ArgumentException($"Schwab lists no options for '{s}'.");
        return new
        {
            symbol = s,
            expirations = list.Select(e => new { date = e.Str("expirationDate"), days = e.Dec("daysToExpiration"), monthly = e.Flag("standard"), root = e.Str("optionRoots") is { } r && r != s ? r : null }),
        };
    });

    [McpServerTool(Name = "get_option_chain", ReadOnly = true)]
    [Description("Calls and puts side by side with prices, greeks, implied volatility and open interest. Covers the next 60 days unless dates are given.")]
    public Task<string> GetOptionChain(string symbol,
        [Description("One expiration, like 2027-01-15. Overrides from and to.")] string? expiration = null,
        [Description("First expiration date.")] string? from = null, [Description("Last expiration date.")] string? to = null,
        [Description("call, put or all.")] string contract_type = "all",
        [Description("How many strikes around the current price, 1-100.")] int strikes = 10,
        [Description("Only this strike. 'strikes' is then ignored.")] decimal? strike = null,
        [Description("all, itm (in the money), ntm (near) or otm (out).")] string range = "all", CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        ToolSupport.Limit(strikes, 100, "strikes");
        if (strike <= 0) throw new ArgumentException("'strike' must be above 0.");
        var s = ToolSupport.Symbol(symbol);
        var type = ToolSupport.Choice(contract_type, "contract_type", "CALL", "PUT", "ALL");
        var wanted = ToolSupport.Choice(range, "range", "ALL", "ITM", "NTM", "OTM");
        var one = ToolSupport.ParseDay(expiration, "expiration");
        var first = one ?? ToolSupport.ParseDay(from, "from") ?? Today;
        var last = one ?? ToolSupport.ParseDay(to, "to") ?? first.AddDays(60);
        if (first < Today) throw new ArgumentException("Expired options aren't available. Use today or a later date.");
        if (last < first) throw new ArgumentException("'from' must be before 'to'.");

        var json = await api.GetAsync("/marketdata/v1/chains", new Query
        {
            { "symbol", s }, { "contractType", type }, { "includeUnderlyingQuote", false }, { "strategy", "SINGLE" }, { "range", wanted == "ALL" ? null : wanted },
            { "fromDate", first }, { "toDate", last }, { "strike", strike },
            { "strikeCount", strike is null ? strikes : null }, // Schwab ignores 'strike' when both are sent
        }, ct);
        var rows = Contracts(json, "callExpDateMap").Concat(Contracts(json, "putExpDateMap"))
            .GroupBy(c => (c.Expiration, Root: c.Raw.Str("optionRoot"))).OrderBy(g => g.Key.Expiration, StringComparer.Ordinal).ThenBy(g => g.Key.Root, StringComparer.Ordinal).ToList();
        if (rows.Count == 0) throw new ArgumentException($"Schwab returned no options for '{s}' with these settings. get_option_expirations lists the dates that exist.");
        return new
        {
            symbol = s,
            underlying_price = json.Dec("underlyingPrice"),
            delayed = json.Flag("isDelayed") is true ? true : (bool?)null,
            expirations = rows.Select(g => new
            {
                date = g.Key.Expiration,
                days = g.First().Raw.Dec("daysToExpiration"),
                root = g.Key.Root != s.TrimStart('$') ? g.Key.Root : null,
                strikes = g.GroupBy(c => c.Raw.Dec("strikePrice")).OrderBy(k => k.Key).Select(k => new
                {
                    strike = k.Key,
                    call = k.Where(c => c.Raw.Str("putCall") == "CALL").Select(c => View(c.Raw)).FirstOrDefault(),
                    put = k.Where(c => c.Raw.Str("putCall") == "PUT").Select(c => View(c.Raw)).FirstOrDefault(),
                }),
            }),
        };
    });

    // {"2027-01-15:16": {"200.0": [contract, ...]}}
    private static IEnumerable<(string Expiration, JsonObject Raw)> Contracts(JsonNode json, string map) =>
        from date in json[map] as JsonObject ?? []
        from strike in date.Value as JsonObject ?? []
        from contract in (strike.Value as JsonArray ?? []).OfType<JsonObject>()
        select (date.Key.Split(':')[0], contract);

    private static object View(JsonObject c) => new
    {
        symbol = c.Str("symbol"), bid = c.Dec("bid"), ask = c.Dec("ask"), mark = c.Dec("mark"), last = c.Dec("last"), iv = c.Dec("volatility"),
        delta = c.Dec("delta"), gamma = c.Dec("gamma"), theta = c.Dec("theta"), vega = c.Dec("vega"), volume = c.Dec("totalVolume"), open_interest = c.Dec("openInterest"),
        non_standard = c.Flag("nonStandard") is true ? true : (bool?)null,
    };

    [McpServerTool(Name = "calculate_theoretical_price", ReadOnly = true)]
    [Description("Prices an option with a model from your own inputs, with greeks. Also gives the implied volatility for a market price.")]
    public Task<string> CalculateTheoreticalPrice([Description("call or put.")] string type, decimal underlying_price, decimal strike,
        [Description("Expiration like 2027-01-15. Give this or 'days'.")] string? expiration = null, [Description("Days until expiration.")] double? days = null,
        [Description("Annual volatility in percent, such as 30.")] double? volatility = null, [Description("Finds the implied volatility for this option price.")] double? market_price = null,
        [Description("Interest rate in percent.")] double interest_rate = 4, [Description("Dividend yield in percent.")] double dividend_yield = 0,
        [Description("american (stocks and ETFs) or european (most index options).")] string style = "american") => ToolSupport.Run(() =>
    {
        var call = ToolSupport.Choice(type, "type", "CALL", "PUT") == "CALL";
        var american = ToolSupport.Choice(style, "style", "AMERICAN", "EUROPEAN") == "AMERICAN";
        if (underlying_price <= 0 || strike <= 0) throw new ArgumentException("'underlying_price' and 'strike' must be above 0.");
        if (expiration is null == days is null) throw new ArgumentException("Give either 'expiration' or 'days'.");
        if (volatility is null && market_price is null) throw new ArgumentException("Give 'volatility', 'market_price' or both.");
        if (volatility is <= 0 or > 1000) throw new ArgumentException("'volatility' is in percent and must be above 0 and at most 1000.");
        if (Math.Abs(interest_rate) > 50 || dividend_yield is < 0 or > 50) throw new ArgumentException("Rates are in percent and can be at most 50.");
        var left = days ?? (MarketTime.At(ToolSupport.ParseDay(expiration, "expiration")!.Value, new TimeOnly(16, 0)) - time.GetUtcNow()).TotalDays;
        if (left is < 0 or > 3650 || double.IsNaN(left)) throw new ArgumentException("The expiration must be from now up to 10 years ahead.");

        var inputs = new OptionInputs(call, (double)underlying_price, (double)strike, left / 365, (volatility ?? 0) / 100, interest_rate / 100, dividend_yield / 100);
        var implied = market_price is { } m ? OptionMath.ImpliedVolatility(inputs, m, american) : null;
        var value = volatility is not null ? OptionMath.Value(inputs, american) : implied is { } iv ? OptionMath.Value(inputs with { Volatility = iv }, american) : null;
        return Task.FromResult<object?>(new
        {
            model = american ? "binomial (American exercise)" : "Black-Scholes-Merton (European exercise)",
            days = Math.Round(left, 2),
            theoretical_price = Round(value?.Price),
            delta = Round(value?.Delta), gamma = Round(value?.Gamma), theta_per_day = Round(value?.Theta), vega = Round(value?.Vega), rho = Round(value?.Rho),
            intrinsic_value = Round(inputs.Intrinsic),
            implied_volatility = implied is { } v ? Math.Round(v * 100, 2) : (double?)null,
            note = market_price is not null && implied is null ? "No volatility gives that price: it is below the option's minimum value or too high." : null,
        });
    });

    private static double? Round(double? v) => v is { } x ? Math.Round(x, 4) : null;

    [McpServerTool(Name = "analyze_option_strategy", ReadOnly = true)]
    [Description("Profit and loss of any combination of options and shares on one symbol: maximum profit and loss, break-evens, greeks, chance of profit, and results at chosen prices and dates. A model, not a promise.")]
    public Task<string> AnalyzeOptionStrategy(StrategyLeg[] legs,
        [Description("Underlying prices to calculate. Spread around the current price if left out.")] decimal[]? prices = null,
        [Description("A date to calculate as well as expiration, like 2027-01-10. Today if left out.")] string? date = null,
        [Description("Adds this many points to every leg's volatility, such as -10 for a drop after earnings.")] double volatility_change = 0,
        [Description("Interest rate in percent.")] double interest_rate = 4, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        if (legs.Length is 0 or > 8) throw new ArgumentException("Give from 1 to 8 legs.");
        if (legs.Any(l => l.quantity == 0)) throw new ArgumentException("A leg's quantity can't be 0.");
        if (prices is { Length: > 50 } || prices?.Any(p => p <= 0) is true) throw new ArgumentException("Give at most 50 prices, all above 0.");
        if (Math.Abs(volatility_change) > 500 || Math.Abs(interest_rate) > 50) throw new ArgumentException("'volatility_change' or 'interest_rate' is out of range.");
        var symbols = legs.Select(l => ToolSupport.Symbol(l.symbol)).ToList();
        var quotes = await market.GetQuotesAsync(symbols, ct);
        var now = time.GetUtcNow();

        var parsed = legs.Zip(symbols, (l, s) =>
        {
            var q = quotes.Require(s);
            return (Leg: l, Symbol: s, Quote: q, Option: OptionSymbol.Parse(s), Price: l.price ?? q.Mark ?? q.Price ?? throw new ArgumentException($"There is no price for '{s}'. Give one."));
        }).ToList();
        var options = parsed.Where(p => p.Option is not null).ToList();
        if (options.Count == 0) throw new ArgumentException("Include at least one option.");
        if (options.Any(p => p.Option!.ExpiresAt <= now)) throw new ArgumentException("One of these options has expired.");
        var underlyings = parsed.Select(p => p.Option is null ? p.Symbol : p.Quote.Raw["reference"].Str("underlying") ?? p.Option.Root).Distinct().ToList();
        if (underlyings.Count > 1) throw new ArgumentException($"All legs must be on the same underlying, but these are on {string.Join(" and ", underlyings)}.");
        var spot = options.Select(p => p.Quote.Raw["quote"].Dec("underlyingPrice")).FirstOrDefault(p => p > 0)
            ?? (await market.GetQuoteAsync(underlyings[0], ct)).Price ?? throw new ArgumentException($"There is no price for '{underlyings[0]}'.");

        var rate = interest_rate / 100;
        var european = underlyings[0].StartsWith('$') || options.Any(p => EuropeanRoots.Contains(p.Option!.Root));
        var models = options.Select(p =>
        {
            var inputs = new OptionInputs(p.Option!.IsCall, (double)spot, (double)p.Option.Strike, p.Option.YearsLeft(now), 0, rate);
            var volatility = p.Quote.Raw["quote"].Dec("volatility") is > 0 and var v ? (double)v / 100 : OptionMath.ImpliedVolatility(inputs, (double)(p.Quote.Mark ?? 0), !european);
            return (p.Option, p.Leg.quantity, p.Price, Volatility: Math.Max(0.01, (volatility ?? throw new ArgumentException($"'{p.Symbol}' has no volatility to calculate with.")) + volatility_change / 100));
        }).ToList();
        var firstExpiry = options.Min(p => p.Option!.Expiration);
        var expiresAt = MarketTime.At(firstExpiry, new TimeOnly(16, 0));
        var sameDay = options.All(p => p.Option!.Expiration == firstExpiry);
        var payoff = parsed.Select(p => p.Option is { } o
            ? new PayoffLeg(o.IsCall ? LegKind.Call : LegKind.Put, p.Leg.quantity, p.Price, o.Strike, o.Expiration, 100)
            : new PayoffLeg(LegKind.Stock, p.Leg.quantity, p.Price)).ToList();

        var at = ToolSupport.ParseDay(date, "date") is { } day && day != MarketTime.Day(now) ? MarketTime.At(day, new TimeOnly(16, 0)) : now;
        if (at < now || at > expiresAt) throw new ArgumentException($"'date' must be from today to the first expiration, {firstExpiry:yyyy-MM-dd}.");

        // European pricing is close enough here, and hundreds of trees per request would not be worth it.
        double ProfitAt(double s, DateTimeOffset when) =>
            models.Sum(m => (double)m.quantity * 100 * (OptionMath.European(new OptionInputs(m.Option.IsCall, s, (double)m.Option.Strike, m.Option.YearsLeft(when), m.Volatility, rate)) is var v
                ? Math.Max(v.Price, european ? 0 : Math.Max(0, m.Option.IsCall ? s - (double)m.Option.Strike : (double)m.Option.Strike - s)) - (double)m.Price : 0))
            + parsed.Where(p => p.Option is null).Sum(p => (double)p.Leg.quantity * (s - (double)p.Price));

        var exact = Payoff.AtExpiration(payoff);
        var volatilityNow = models.Average(m => m.Volatility);
        var years = options.Min(p => p.Option!.YearsLeft(now));
        var grid = prices ?? [.. new[] { -2, -1.5, -1, -0.5, 0, 0.5, 1, 1.5, 2 }.Select(d => Math.Round(spot * (decimal)Math.Exp(d * volatilityNow * Math.Sqrt(years)), 2)).Distinct()];
        return new
        {
            underlying = underlyings[0],
            underlying_price = spot,
            first_expiration = firstExpiry,
            net_cost = Math.Round(exact.Cost, 2),
            cost_note = exact.Cost < 0 ? "A negative cost is money received." : null,
            // With several dates the result at the first one depends on the model, so there is no exact answer to give.
            at_expiration = sameDay ? new { max_profit = Limit(exact.MaxProfit), max_loss = Limit(exact.MaxLoss), break_evens = exact.BreakEvens } : null,
            worst_case_loss = Payoff.WorstLoss(payoff) is { } worst ? Math.Round(worst, 2) : exact.MaxLoss is null ? "unlimited" : (object)"can't be worked out",
            note = sameDay ? null : "The legs expire on different dates. Results are for the first expiration, with the later options at their modelled value.",
            chance_of_profit_percent = Math.Round(100 * Chance(s => ProfitAt(s, expiresAt), (double)spot, volatilityNow, years, rate), 1),
            greeks = new
            {
                delta = Net("delta", 1), gamma = Net("gamma", 0), theta_per_day = Net("theta", 0), vega = Net("vega", 0),
            },
            profit_and_loss = grid.Order().Select(p => new
            {
                price = p, on_date = Math.Round(ProfitAt((double)p, at), 2), at_first_expiration = Math.Round(ProfitAt((double)p, expiresAt), 2),
            }),
            date_used = MarketTime.Day(at),
            legs = parsed.Select(p => new { symbol = p.Symbol, p.Leg.quantity, price = p.Price, iv = p.Quote.Raw["quote"].Dec("volatility") }),
        };

        decimal? Net(string greek, decimal perShare)
        {
            var values = parsed.Select(p => p.Option is null ? p.Leg.quantity * perShare : p.Quote.Raw["quote"].Dec(greek) * p.Leg.quantity * 100).ToList();
            return values.Contains(null) ? null : Math.Round(values.Sum()!.Value, 2);
        }
    });

    private static object Limit(decimal? amount) => amount is { } a ? Math.Round(a, 2) : "unlimited";

    /// <summary>The probability of ending in profit if prices follow the usual bell curve of returns.</summary>
    internal static double Chance(Func<double, double> profit, double spot, double volatility, double years, double rate)
    {
        const int slices = 2000;
        const double width = 6;
        var spread = volatility * Math.Sqrt(years);
        if (spread <= 0) return profit(spot) > 0 ? 1 : 0;
        var drift = (rate - volatility * volatility / 2) * years;
        double total = 0;
        for (var i = 0; i < slices; i++)
        {
            double low = -width + 2 * width * i / slices, high = low + 2 * width / slices;
            if (profit(spot * Math.Exp(drift + spread * (low + high) / 2)) > 0) total += OptionMath.NormalCdf(high) - OptionMath.NormalCdf(low);
        }
        return total;
    }
}
