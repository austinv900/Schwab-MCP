namespace SchwabMcp.Server.Analysis;

/// <param name="Theta">Change in value per calendar day.</param>
/// <param name="Vega">Change in value per volatility point.</param>
/// <param name="Rho">Change in value per percentage point of interest.</param>
public sealed record OptionValue(double Price, double Delta, double Gamma, double Theta, double Vega, double Rho);

/// <param name="Years">Time left, as a fraction of 365 days.</param>
/// <param name="Volatility">Annual, as a fraction: 0.3 is 30%. Rates work the same way.</param>
public sealed record OptionInputs(bool IsCall, double Spot, double Strike, double Years, double Volatility, double Rate = 0, double Dividend = 0)
{
    public double Intrinsic => Math.Max(0, IsCall ? Spot - Strike : Strike - Spot);
}

/// <summary>Black-Scholes-Merton for European options and a binomial tree for American ones.</summary>
public static class OptionMath
{
    private const int Steps = 400;
    private const double Day = 1 / 365.0;

    public static double NormalCdf(double x)
    {
        // Hart's rational approximation (as published by West), accurate to about 1e-15.
        var z = Math.Abs(x);
        if (z > 37) return x > 0 ? 1 : 0;
        var e = Math.Exp(-z * z / 2);
        double tail;
        if (z < 7.07106781186547)
        {
            var n = ((((((3.52624965998911e-02 * z + 0.700383064443688) * z + 6.37396220353165) * z + 33.912866078383) * z + 112.079291497871) * z + 221.213596169931) * z + 220.206867912376);
            var d = (((((((8.83883476483184e-02 * z + 1.75566716318264) * z + 16.064177579207) * z + 86.7807322029461) * z + 296.564248779674) * z + 637.333633378831) * z + 793.826512519948) * z + 440.413735824752);
            tail = e * n / d;
        }
        else tail = e / (z + 1 / (z + 2 / (z + 3 / (z + 4 / (z + 0.65))))) / 2.506628274631;
        return x > 0 ? 1 - tail : tail;
    }

    private static double Density(double x) => Math.Exp(-x * x / 2) / Math.Sqrt(2 * Math.PI);

    public static OptionValue European(OptionInputs i)
    {
        if (i.Years <= 0 || i.Volatility <= 0) return Settled(i);
        var root = i.Volatility * Math.Sqrt(i.Years);
        var d1 = (Math.Log(i.Spot / i.Strike) + (i.Rate - i.Dividend + i.Volatility * i.Volatility / 2) * i.Years) / root;
        var d2 = d1 - root;
        var spot = i.Spot * Math.Exp(-i.Dividend * i.Years);
        var strike = i.Strike * Math.Exp(-i.Rate * i.Years);
        var sign = i.IsCall ? 1 : -1;
        var (n1, n2) = (NormalCdf(sign * d1), NormalCdf(sign * d2));
        return new OptionValue(
            sign * (spot * n1 - strike * n2),
            sign * Math.Exp(-i.Dividend * i.Years) * n1,
            Math.Exp(-i.Dividend * i.Years) * Density(d1) / (i.Spot * root),
            (-spot * Density(d1) * i.Volatility / (2 * Math.Sqrt(i.Years)) - sign * i.Rate * strike * n2 + sign * i.Dividend * spot * n1) * Day,
            spot * Density(d1) * Math.Sqrt(i.Years) / 100,
            sign * strike * i.Years * n2 / 100);
    }

    public static OptionValue American(OptionInputs i)
    {
        if (i.Years <= 0 || i.Volatility <= 0) return Settled(i);
        var (price, delta, gamma, theta) = Tree(i);
        double Bump(Func<double, OptionInputs> with, double size) => (Tree(with(size)).Price - Tree(with(-size)).Price) / (2 * size) / 100;
        var volStep = Math.Min(0.01, i.Volatility / 2);
        return new OptionValue(price, delta, gamma, theta, Bump(s => i with { Volatility = i.Volatility + s }, volStep), Bump(s => i with { Rate = i.Rate + s }, 0.001));
    }

    public static OptionValue Value(OptionInputs i, bool american) => american ? American(i) : European(i);

    private static OptionValue Settled(OptionInputs i) =>
        new(i.Intrinsic, i.Intrinsic > 0 ? i.IsCall ? 1 : -1 : 0, 0, 0, 0, 0);

    private static (double Price, double Delta, double Gamma, double Theta) Tree(OptionInputs i)
    {
        var dt = i.Years / Steps;
        // With almost no volatility the growth rate can leave the tree's range, which would make probabilities invalid.
        var up = Math.Exp(Math.Max(i.Volatility * Math.Sqrt(dt), Math.Abs(i.Rate - i.Dividend) * dt * 1.0001));
        var down = 1 / up;
        var p = (Math.Exp((i.Rate - i.Dividend) * dt) - down) / (up - down);
        var discount = Math.Exp(-i.Rate * dt);
        double Exercise(int step, int ups) => i.Spot * Math.Pow(up, 2 * ups - step) is var s && i.IsCall ? s - i.Strike : i.Strike - s;

        var v = new double[Steps + 1];
        for (var k = 0; k <= Steps; k++) v[k] = Math.Max(0, Exercise(Steps, k));
        double delta = 0, gamma = 0, middle = 0;
        for (var step = Steps - 1; step >= 0; step--)
        {
            for (var k = 0; k <= step; k++) v[k] = Math.Max(discount * (p * v[k + 1] + (1 - p) * v[k]), Exercise(step, k));
            if (step == 2)
            {
                double su = i.Spot * up * up, sd = i.Spot * down * down;
                gamma = ((v[2] - v[1]) / (su - i.Spot) - (v[1] - v[0]) / (i.Spot - sd)) / ((su - sd) / 2);
                middle = v[1];
            }
            else if (step == 1) delta = (v[1] - v[0]) / (i.Spot * up - i.Spot * down);
        }
        return (v[0], delta, gamma, (middle - v[0]) / (2 * dt) * Day);
    }

    /// <summary>The volatility at which the model gives this price, or null if no volatility does.</summary>
    public static double? ImpliedVolatility(OptionInputs i, double price, bool american)
    {
        if (i.Years <= 0 || price <= 0) return null;
        double low = 0.001, high = 10;
        double At(double volatility) => Value(i with { Volatility = volatility }, american).Price;
        if (price < At(low) - 1e-9 || price > At(high)) return null;
        // At the very bottom any small volatility fits, so the answer would mean nothing.
        if (price <= At(low) + 1e-6) return null;
        for (var n = 0; n < 60 && high - low > 1e-6; n++)
        {
            var mid = (low + high) / 2;
            if (At(mid) < price) low = mid; else high = mid;
        }
        return (low + high) / 2;
    }
}
