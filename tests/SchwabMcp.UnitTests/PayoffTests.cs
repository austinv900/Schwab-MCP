using SchwabMcp.Server.Analysis;
using static SchwabMcp.Server.Analysis.LegKind;

namespace SchwabMcp.UnitTests;

public sealed class PayoffTests
{
    private static readonly DateOnly Near = new(2027, 1, 15), Far = new(2027, 3, 19);
    private static PayoffLeg C(decimal q, decimal strike, decimal price, DateOnly? e = null) => new(Call, q, price, strike, e ?? Near, 100);
    private static PayoffLeg P(decimal q, decimal strike, decimal price, DateOnly? e = null) => new(Put, q, price, strike, e ?? Near, 100);
    private static PayoffLeg S(decimal q, decimal price) => new(Stock, q, price);

    /// <summary>Legs, cost, maximum profit, maximum loss, break-evens.</summary>
    public static TheoryData<string, PayoffLeg[], decimal, decimal?, decimal?, decimal[]> Strategies => new()
    {
        { "long call", [C(1, 100, 5)], 500, null, 500, [105] },
        { "long put", [P(1, 100, 5)], 500, 9500, 500, [95] },
        { "naked call", [C(-1, 100, 5)], -500, 500, null, [105] },
        { "cash-secured put", [P(-1, 100, 5)], -500, 500, 9500, [95] },
        { "covered call", [S(100, 98), C(-1, 100, 5)], 9300, 700, 9300, [93] },
        { "protective put", [S(100, 100), P(1, 95, 2)], 10200, null, 700, [102] },
        { "short stock", [S(-100, 50)], -5000, 5000, null, [50] },
        { "bull call spread", [C(1, 100, 5), C(-1, 110, 2)], 300, 700, 300, [103] },
        { "bear call spread", [C(-1, 100, 5), C(1, 110, 2)], -300, 300, 700, [103] },
        { "bull put spread", [P(-1, 100, 5), P(1, 90, 2)], -300, 300, 700, [97] },
        { "iron condor", [P(1, 80, 1), P(-1, 90, 2), C(-1, 110, 2), C(1, 120, 1)], -200, 200, 800, [88, 112] },
        { "long straddle", [C(1, 100, 5), P(1, 100, 5)], 1000, null, 1000, [90, 110] },
        { "butterfly", [C(1, 90, 12), C(-2, 100, 5), C(1, 110, 2)], 400, 600, 400, [94, 106] },
        { "call ratio spread", [C(1, 100, 5), C(-2, 110, 2)], 100, 900, null, [101, 119] },
        { "back spread", [C(-1, 100, 5), C(2, 110, 2)], -100, null, 900, [101, 119] },
        { "risk reversal", [P(-1, 90, 2), C(1, 110, 2)], 0, null, 9000, [90, 110] },
    };

    [Theory]
    [MemberData(nameof(Strategies))]
    public void Known_strategies(string name, PayoffLeg[] legs, decimal cost, decimal? profit, decimal? loss, decimal[] breakEvens)
    {
        var r = Payoff.AtExpiration(legs);
        Assert.Equal((name, cost, profit, loss), (name, r.Cost, r.MaxProfit, r.MaxLoss));
        // A risk reversal is flat at zero between its strikes, so both ends count.
        Assert.Equal(breakEvens, r.BreakEvens);
        Assert.Equal(loss, Payoff.WorstLoss(legs));
    }

    [Fact]
    public void A_later_bought_option_covers_an_earlier_sold_one_but_not_the_reverse()
    {
        Assert.Equal(300, Payoff.WorstLoss([C(-1, 100, 2, Near), C(1, 100, 5, Far)])); // calendar: the cost
        Assert.Equal(800, Payoff.WorstLoss([C(-1, 100, 5, Near), C(1, 110, 3, Far)])); // diagonal: the width less the credit
        Assert.Null(Payoff.WorstLoss([C(1, 100, 2, Near), C(-1, 100, 5, Far)])); // the sold call is left uncovered
        Assert.Equal(9700, Payoff.WorstLoss([P(1, 100, 2, Near), P(-1, 100, 5, Far)]));
    }

    [Fact]
    public void Options_sold_for_different_dates_are_not_guessed_at() =>
        Assert.Null(Payoff.WorstLoss([C(-1, 100, 5, Near), P(-1, 100, 5, Far), C(1, 110, 1, Far), P(1, 90, 1, Far)]));

    [Fact]
    public void Bought_options_with_different_dates_can_all_expire_worthless() =>
        Assert.Equal(3000, Payoff.WorstLoss([C(1, 90, 15, Near), P(1, 110, 15, Far)]));

    [Fact]
    public void A_guaranteed_profit_has_no_loss() => Assert.Equal(0, Payoff.WorstLoss([C(1, 100, 1), C(-1, 100, 2)]));
}
