using SchwabMcp.Server.Analysis;

namespace SchwabMcp.UnitTests;

public sealed class OptionMathTests
{
    [Theory]
    [InlineData(0, 0.5)]
    [InlineData(1.96, 0.9750021048517795)]
    [InlineData(-1.96, 0.0249978951482205)]
    [InlineData(8, 0.9999999999999994)]
    [InlineData(-50, 0)]
    public void Normal_distribution(double x, double expected) => Assert.Equal(expected, OptionMath.NormalCdf(x), 12);

    [Theory] // Hull, Options, Futures, and Other Derivatives
    [InlineData(true, 42, 40, 0.5, 0.2, 0.1, 0, 4.7594)]
    [InlineData(false, 42, 40, 0.5, 0.2, 0.1, 0, 0.8086)]
    [InlineData(true, 100, 100, 1, 0.2, 0.05, 0, 10.4506)]
    [InlineData(false, 100, 100, 1, 0.2, 0.05, 0, 5.5735)]
    [InlineData(true, 930, 900, 2 / 12.0, 0.2, 0.08, 0.03, 51.83)]
    public void European_prices_match_published_values(bool call, double spot, double strike, double years, double vol, double rate, double dividend, double expected) =>
        Assert.Equal(expected, OptionMath.European(new(call, spot, strike, years, vol, rate, dividend)).Price, 2);

    [Fact]
    public void European_greeks_match_published_values()
    {
        var v = OptionMath.European(new(true, 100, 100, 1, 0.2, 0.05));
        Assert.Equal(0.6368, v.Delta, 4);
        Assert.Equal(0.01876, v.Gamma, 5);
        Assert.Equal(-6.4140 / 365, v.Theta, 5);
        Assert.Equal(0.37524, v.Vega, 4);
        Assert.Equal(0.53232, v.Rho, 4);
    }

    [Fact]
    public void American_puts_are_worth_more_and_match_published_values()
    {
        Assert.Equal(4.284, OptionMath.American(new(false, 50, 50, 5 / 12.0, 0.4, 0.1)).Price, 2);
        Assert.Equal(6.090, OptionMath.American(new(false, 100, 100, 1, 0.2, 0.05)).Price, 2);
        // Never worth less than exercising now.
        Assert.Equal(50, OptionMath.American(new(false, 50, 100, 1, 0.2, 0.1)).Price, 6);
    }

    [Fact]
    public void Without_dividends_an_American_call_equals_a_European_one()
    {
        var i = new OptionInputs(true, 100, 105, 0.5, 0.3, 0.04);
        var (a, e) = (OptionMath.American(i), OptionMath.European(i));
        Assert.Equal(e.Price, a.Price, 1);
        Assert.Equal(e.Delta, a.Delta, 2);
        Assert.Equal(e.Gamma, a.Gamma, 3);
        Assert.Equal(e.Theta, a.Theta, 3);
        Assert.Equal(e.Vega, a.Vega, 2);
        Assert.Equal(e.Rho, a.Rho, 2);
    }

    [Theory]
    [InlineData(true, 0.05)]
    [InlineData(false, 0.05)]
    [InlineData(true, 0.6)]
    [InlineData(false, 2.5)]
    public void Implied_volatility_finds_the_input_again(bool call, double vol)
    {
        foreach (var american in new[] { true, false })
        {
            var i = new OptionInputs(call, 100, 102, 0.25, vol, 0.04, 0.01);
            Assert.Equal(vol, OptionMath.ImpliedVolatility(i, OptionMath.Value(i, american).Price, american)!.Value, 3);
        }
    }

    [Fact]
    public void Impossible_prices_have_no_implied_volatility()
    {
        var i = new OptionInputs(true, 100, 80, 0.25, 0);
        Assert.Null(OptionMath.ImpliedVolatility(i, 15, true)); // below the 20 it is worth when exercised
        Assert.Null(OptionMath.ImpliedVolatility(i, 101, true));
        Assert.Null(OptionMath.ImpliedVolatility(i, 0, true));
        Assert.Null(OptionMath.ImpliedVolatility(i with { Years = 0 }, 25, true));
    }

    [Theory]
    [InlineData(true, 105, 5, 1)]
    [InlineData(true, 95, 0, 0)]
    [InlineData(false, 95, 5, -1)]
    [InlineData(false, 105, 0, 0)]
    public void At_expiration_only_intrinsic_value_is_left(bool call, double spot, double price, double delta)
    {
        foreach (var american in new[] { true, false })
        {
            var v = OptionMath.Value(new(call, spot, 100, 0, 0.3, 0.04), american);
            Assert.Equal((price, delta, 0.0), (v.Price, v.Delta, v.Theta));
        }
    }

    [Fact]
    public void Tiny_volatility_and_high_rates_stay_finite()
    {
        foreach (var call in new[] { true, false })
        {
            var v = OptionMath.American(new(call, 100, 100, 2, 0.001, 0.5, 0));
            Assert.All(new[] { v.Price, v.Delta, v.Gamma, v.Theta, v.Vega, v.Rho }, x => Assert.True(double.IsFinite(x)));
            Assert.InRange(v.Price, 0, 100);
        }
    }
}

public sealed class OptionSymbolTests
{
    [Theory]
    [InlineData("AAPL  270115C00200000", "AAPL", true, 200)]
    [InlineData("AAPL270115C00200000", "AAPL", true, 200)]
    [InlineData(".AAPL270115C200", "AAPL", true, 200)]
    [InlineData(".aapl270115p197.5", "AAPL", false, 197.5)]
    [InlineData("F     270115P00010500", "F", false, 10.5)]
    [InlineData("AAPL1 270115C00200000", "AAPL1", true, 200)]
    [InlineData(".SPXW270115C6000", "SPXW", true, 6000)]
    public void Reads_both_formats(string text, string root, bool call, double strike)
    {
        var o = OptionSymbol.Parse(text)!;
        Assert.Equal((root, new DateOnly(2027, 1, 15), call, (decimal)strike), (o.Root, o.Expiration, o.IsCall, o.Strike));
        Assert.Equal(21, o.ToString().Length);
        Assert.Equal(o, OptionSymbol.Parse(o.ToString()));
    }

    [Theory]
    [InlineData("AAPL")]
    [InlineData("AAPL  271315C00200000")]
    [InlineData("AAPL  270115X00200000")]
    [InlineData(".AAPL270115C0")]
    [InlineData("$SPX")]
    [InlineData("")]
    [InlineData(null)]
    public void Leaves_everything_else_alone(string? text) => Assert.Null(OptionSymbol.Parse(text));

    [Fact]
    public void Expires_at_the_New_York_close_in_summer_and_winter()
    {
        Assert.Equal(new DateTimeOffset(2027, 1, 15, 21, 0, 0, TimeSpan.Zero), OptionSymbol.Parse(".A270115C1")!.ExpiresAt.ToUniversalTime());
        Assert.Equal(new DateTimeOffset(2027, 7, 16, 20, 0, 0, TimeSpan.Zero), OptionSymbol.Parse(".A270716C1")!.ExpiresAt.ToUniversalTime());
        Assert.Equal(0, OptionSymbol.Parse(".A270115C1")!.YearsLeft(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero)));
    }
}
