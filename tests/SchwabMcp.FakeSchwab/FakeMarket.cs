using System.Globalization;
using System.Text.Json.Nodes;

namespace SchwabMcp.FakeSchwab;

/// <summary>Predictable market data in the shapes Schwab returns, including its odd ones.</summary>
public static class FakeMarket
{
    public static JsonObject Quotes(FakeState state, IEnumerable<string> symbols)
    {
        var result = new JsonObject();
        var invalid = new JsonArray();
        foreach (var symbol in symbols)
        {
            if (Contract(state, symbol) is { } contract) result[symbol] = OptionQuote(contract);
            else if (state.Prices.TryGetValue(symbol, out var price)) result[symbol] = Quote(symbol, price);
            else invalid.Add(symbol);
        }
        if (invalid.Count > 0) result["errors"] = new JsonObject { ["invalidSymbols"] = invalid };
        return result;
    }

    private static JsonObject Quote(string symbol, decimal price) => new()
    {
        ["assetMainType"] = symbol[0] switch { '$' => "INDEX", '/' => "FUTURE", _ => "EQUITY" }, ["symbol"] = symbol, ["realtime"] = true,
        ["quote"] = new JsonObject
        {
            ["bidPrice"] = price - 0.05m, ["askPrice"] = price + 0.05m, ["lastPrice"] = price, ["mark"] = price, ["bidSize"] = 100, ["askSize"] = 200,
            ["openPrice"] = price * 0.99m, ["highPrice"] = price * 1.01m, ["lowPrice"] = price * 0.98m, ["closePrice"] = price * 0.98m,
            ["netChange"] = price * 0.02m, ["netPercentChange"] = 2.0408m, ["totalVolume"] = 1_500_000, ["52WeekHigh"] = price * 1.2m, ["52WeekLow"] = price * 0.7m,
            ["quoteTime"] = 1_790_000_000_000, ["tradeTime"] = 1_790_000_000_000, ["securityStatus"] = "Normal",
        },
        ["fundamental"] = new JsonObject { ["avg10DaysVolume"] = 1_000_000, ["avg1YearVolume"] = 900_000, ["divYield"] = 0.5m, ["eps"] = 5, ["peRatio"] = price / 5 },
        ["reference"] = new JsonObject { ["description"] = symbol + " Inc", ["exchangeName"] = "NASDAQ", ["cusip"] = "000000000", ["isShortable"] = true, ["isHardToBorrow"] = false },
        ["regular"] = new JsonObject { ["regularMarketLastPrice"] = price },
    };

    private static JsonObject OptionQuote(JsonObject c) => new()
    {
        ["assetMainType"] = "OPTION", ["symbol"] = c["symbol"]!.DeepClone(), ["realtime"] = true,
        ["quote"] = new JsonObject
        {
            ["bidPrice"] = c["bid"]!.DeepClone(), ["askPrice"] = c["ask"]!.DeepClone(), ["lastPrice"] = c["last"]!.DeepClone(), ["mark"] = c["mark"]!.DeepClone(), ["delta"] = c["delta"]!.DeepClone(), ["gamma"] = 0.02, ["theta"] = -0.05, ["vega"] = 0.1, ["rho"] = 0.01,
            ["volatility"] = c["volatility"]!.DeepClone(), ["openInterest"] = c["openInterest"]!.DeepClone(), ["underlyingPrice"] = c["underlyingPrice"]!.DeepClone(),
        },
        ["reference"] = new JsonObject { ["contractType"] = (string)c["putCall"]! == "CALL" ? "C" : "P", ["strikePrice"] = c["strikePrice"]!.DeepClone(), ["underlying"] = c["optionRoot"]!.DeepClone(), ["multiplier"] = 100 },
    };

    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);
    public static readonly int[] ExpiryDays = [7, 30, 60, 180];
    public static DateOnly Expiry(int index) => Today.AddDays(ExpiryDays[index]);

    public static string OptionSymbol(string underlying, DateOnly expiry, char type, decimal strike) =>
        $"{underlying.TrimStart('$'),-6}{expiry.ToString("yyMMdd", CultureInfo.InvariantCulture)}{type}{(int)(strike * 1000):D8}";

    private static JsonObject? Contract(FakeState state, string symbol)
    {
        if (symbol.Length != 21 || !decimal.TryParse(symbol[13..], CultureInfo.InvariantCulture, out var strike)) return null;
        var root = symbol[..6].Trim();
        if (!DateOnly.TryParseExact(symbol[6..12], "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry)) return null;
        return state.Prices.TryGetValue(root, out var price) || state.Prices.TryGetValue("$" + root, out price)
            ? Contract(root, price, expiry, symbol[12], strike / 1000) : null;
    }

    private static JsonObject Contract(string root, decimal price, DateOnly expiry, char type, decimal strike)
    {
        var days = expiry.DayNumber - Today.DayNumber;
        var intrinsic = Math.Max(0, type == 'C' ? price - strike : strike - price);
        var distance = (double)(Math.Abs(price - strike) / price);
        var time = (decimal)Math.Round((double)price * 0.12 * Math.Sqrt(Math.Max(days, 0) / 365.0) * Math.Exp(-distance * 8), 2);
        var mark = intrinsic + time;
        var callDelta = Math.Round(1 / (1 + Math.Exp((double)((strike - price) / price) * 20)), 3);
        return new JsonObject
        {
            ["putCall"] = type == 'C' ? "CALL" : "PUT", ["symbol"] = OptionSymbol(root, expiry, type, strike), ["optionRoot"] = root,
            ["description"] = $"{root} {expiry:MM/dd/yyyy} {strike} {type}", ["bid"] = Math.Max(0, mark - 0.05m), ["ask"] = mark + 0.05m, ["last"] = mark, ["mark"] = mark,
            ["bidSize"] = 10, ["askSize"] = 12, ["totalVolume"] = 500, ["openInterest"] = 1000, ["volatility"] = 30.0, ["delta"] = type == 'C' ? callDelta : Math.Round(callDelta - 1, 3),
            ["gamma"] = 0.02, ["theta"] = -0.05, ["vega"] = 0.1, ["rho"] = 0.01, ["strikePrice"] = strike, ["expirationDate"] = $"{expiry:yyyy-MM-dd}T21:00:00.000+00:00",
            ["daysToExpiration"] = days, ["multiplier"] = 100.0, ["inTheMoney"] = intrinsic > 0, ["intrinsicValue"] = intrinsic, ["timeValue"] = time, ["theoreticalOptionValue"] = mark,
            ["breakEven"] = type == 'C' ? strike + mark : strike - mark, ["exerciseType"] = "A", ["settlementType"] = "P", ["nonStandard"] = false, ["underlyingPrice"] = price,
        };
    }

    public static IResult Chain(FakeState state, IQueryCollection q)
    {
        var symbol = q["symbol"].ToString();
        if (DateOnly.TryParse(q["fromDate"], CultureInfo.InvariantCulture, out var from) && from < Today)
            return Results.Json(new { errors = new[] { new { id = "1", status = "400", title = "Bad Request", detail = "fromDate must not be in the past" } } }, statusCode: 400);
        // The real gateway fails on SPY's full chain, so requests have to be bounded.
        if (symbol == "SPY" && !q.ContainsKey("strikeCount") && !q.ContainsKey("toDate")) return Results.StatusCode(502);
        if (!state.Prices.TryGetValue(symbol, out var price))
            return Results.Json(new { symbol, status = "FAILED", underlyingPrice = 0, callExpDateMap = new { }, putExpDateMap = new { } });

        var step = price switch { >= 1000 => 50m, >= 100 => 5m, _ => 1m };
        var atm = Math.Round(price / step) * step;
        var count = int.TryParse(q["strikeCount"], out var n) ? Math.Clamp(n, 0, 21) : 21;
        var strikes = Enumerable.Range(0, 21).Select(i => atm + (i - 10) * step).OrderBy(s => Math.Abs(s - price)).ThenBy(s => s).Take(count).Order().ToList();
        if (decimal.TryParse(q["strike"], CultureInfo.InvariantCulture, out var exact) && !q.ContainsKey("strikeCount")) strikes = [.. strikes.Where(s => s == exact)];
        var to = DateOnly.TryParse(q["toDate"], CultureInfo.InvariantCulture, out var t) ? t : DateOnly.MaxValue;

        JsonObject Map(char type)
        {
            var map = new JsonObject();
            foreach (var days in ExpiryDays)
            {
                var expiry = Today.AddDays(days);
                if (expiry < from || expiry > to) continue;
                var byStrike = new JsonObject();
                foreach (var s in strikes)
                {
                    var c = Contract(symbol.TrimStart('$'), price, expiry, type, s);
                    var itm = (bool)c["inTheMoney"]!;
                    if (q["range"] == "ITM" && !itm || q["range"] == "OTM" && itm) continue;
                    // Far strikes with no market carry Schwab's -999 marker.
                    if (Math.Abs(s - price) >= 10 * step) { c["volatility"] = -999.0; c["theoreticalOptionValue"] = -999.0; }
                    byStrike[s.ToString("0.0##", CultureInfo.InvariantCulture)] = new JsonArray(c);
                }
                if (byStrike.Count > 0) map[$"{expiry:yyyy-MM-dd}:{days}"] = byStrike;
            }
            return map;
        }
        return Results.Json(new JsonObject
        {
            ["symbol"] = symbol, ["status"] = "SUCCESS", ["underlying"] = null, ["strategy"] = "SINGLE", ["interestRate"] = 4.0, ["volatility"] = 29.0, ["isDelayed"] = false,
            ["underlyingPrice"] = price, ["daysToExpiration"] = 0, ["dividendYield"] = 0.5,
            ["callExpDateMap"] = q["contractType"] == "PUT" ? new JsonObject() : Map('C'), ["putExpDateMap"] = q["contractType"] == "CALL" ? new JsonObject() : Map('P'),
        });
    }

    public static JsonObject Expirations(FakeState state, string symbol) => new()
    {
        ["status"] = null,
        ["expirationList"] = new JsonArray([.. (state.Prices.ContainsKey(symbol) ? ExpiryDays : []).Select(d => (JsonNode)new JsonObject
        {
            ["expirationDate"] = Today.AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["daysToExpiration"] = d, ["expirationType"] = d == 30 ? "S" : "W", ["standard"] = d == 30, ["settlementType"] = "P", ["optionRoots"] = symbol,
        })]),
    };

    /// <summary>A gentle wave around the current price that ends exactly on it, unless a test supplied candles.</summary>
    public static IResult History(FakeState state, IQueryCollection q)
    {
        var symbol = q["symbol"].ToString();
        var from = long.TryParse(q["startDate"], out var s) ? s : 0;
        var to = long.TryParse(q["endDate"], out var e) ? e : long.MaxValue;
        if (!state.Candles.TryGetValue(symbol, out var all))
        {
            if (!state.Prices.TryGetValue(symbol, out var price)) return Results.Json(new { symbol, empty = true, candles = Array.Empty<object>() });
            var step = q["frequencyType"].ToString() switch
            {
                "minute" => TimeSpan.FromMinutes(int.Parse(q["frequency"].ToString())), "weekly" => TimeSpan.FromDays(7), "monthly" => TimeSpan.FromDays(30), _ => TimeSpan.FromDays(1),
            };
            var end = DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(-1).AddHours(6);
            all = [.. Enumerable.Range(0, 400).Select(i =>
            {
                var back = 399 - i;
                var close = Math.Round(price * (1 + 0.05m * (decimal)Math.Sin(back / 10.0) - 0.0002m * back), 2);
                return Candle(new DateTimeOffset(end, TimeSpan.Zero) - step * back, close * 0.995m, close * 1.01m, close * 0.99m, close, 1_000_000 + 1000 * i);
            })];
        }
        var window = all.Where(c => (long)c["datetime"]! >= from && (long)c["datetime"]! <= to).Select(c => c.DeepClone()).ToArray();
        return Results.Json(new JsonObject { ["symbol"] = symbol, ["empty"] = window.Length == 0, ["candles"] = new JsonArray(window) });
    }

    public static JsonObject Candle(DateTimeOffset time, decimal open, decimal high, decimal low, decimal close, long volume) => new()
    {
        ["open"] = open, ["high"] = high, ["low"] = low, ["close"] = close, ["volume"] = volume, ["datetime"] = time.ToUnixTimeMilliseconds(),
    };

    public static JsonObject Instruments(FakeState state, IQueryCollection q)
    {
        var fundamental = q["projection"] == "fundamental";
        var wanted = q["symbol"].ToString().Split(',');
        var hits = q["projection"].ToString() is "symbol-search" or "fundamental"
            ? state.Prices.Keys.Where(k => wanted.Contains(k)) : state.Prices.Keys.Where(k => (k + " INC").Contains(wanted[0].Trim('.', '*'), StringComparison.OrdinalIgnoreCase));
        var list = new JsonArray([.. hits.Order().Select(k => (JsonNode)new JsonObject
        {
            ["symbol"] = k, ["description"] = k + " INC", ["exchange"] = "NASDAQ", ["assetType"] = "EQUITY", ["cusip"] = "000000000",
            ["fundamental"] = fundamental ? new JsonObject { ["symbol"] = k, ["high52"] = 240, ["low52"] = 140, ["dividendYield"] = 0.5, ["peRatio"] = k == "F" ? 8 : 30, ["marketCap"] = 1_000_000_000, ["eps"] = 5, ["beta"] = 1.2, ["pcfRatio"] = 0 } : null,
        })]);
        return list.Count == 0 ? [] : new JsonObject { ["instruments"] = list };
    }
}
