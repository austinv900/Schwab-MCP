using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Trading;

namespace SchwabMcp.UnitTests;

public sealed class PermissionTests
{
    private static OrderService Service(bool configured, bool readOnly, params string[] scopes) =>
        new(null!, null!, new SignedInUser("u", scopes, 50), new ServerOptions { TradingConfigured = configured, ReadOnly = readOnly, MaxOrderCostUsd = 100 }, null!, null!, TimeProvider.System);

    /// <summary>These tools are hidden already. This is the second lock, in case that ever fails.</summary>
    [Fact]
    public void Orders_need_a_trading_server_and_a_trading_login()
    {
        Service(true, false, Scopes.All).RequirePermission();
        Assert.Contains("doesn't allow", Assert.Throws<OrderRefusedException>(Service(true, true, Scopes.All).RequirePermission).Message);
        Assert.Contains("doesn't allow", Assert.Throws<OrderRefusedException>(Service(false, false, Scopes.All).RequirePermission).Message);
        Assert.Contains("read-only", Assert.Throws<OrderRefusedException>(Service(true, false, Scopes.Read).RequirePermission).Message);
        Assert.Equal(50, Service(true, false, Scopes.All).Cap);
    }

    [Fact]
    public void Without_a_request_or_a_user_there_is_no_identity()
    {
        var accessor = new HttpContextAccessor();
        Assert.Throws<InvalidOperationException>(() => new HttpCurrentUser(accessor).UserId);
        accessor.HttpContext = new DefaultHttpContext();
        Assert.Throws<InvalidOperationException>(() => new HttpCurrentUser(accessor).UserId);
    }

    [Theory]
    [InlineData(null, "schwab:read schwab:trade")]
    [InlineData("", "schwab:read schwab:trade")]
    [InlineData("schwab:read", "schwab:read")]
    [InlineData("schwab:trade", "schwab:read schwab:trade")]
    [InlineData("schwab:read other", null)]
    public void Scopes_are_resolved(string? requested, string? expected) => Assert.Equal(expected?.Split(' '), Scopes.Resolve(requested, Scopes.All));

    [Fact]
    public void Trading_cannot_be_requested_where_it_is_not_allowed() => Assert.Null(Scopes.Resolve("schwab:trade", [Scopes.Read]));

    [Fact]
    public void One_time_values_expire_and_are_limited_in_number()
    {
        var clock = new FakeTimeProvider();
        var store = new OneTimeStore<string>(clock, TimeSpan.FromMinutes(1));
        var first = store.Add("a");
        Assert.Equal(("a", "a", null), (store.Peek(first), store.Take(first), store.Take(first)));
        Assert.Null(store.Peek(null));
        Assert.Null(store.Take(null));
        var late = store.Add("b");
        for (var i = 1; i < 10_000; i++) store.Add("x");
        Assert.Throws<InvalidOperationException>(() => store.Add("too many"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(store.Peek(late));
        Assert.Null(store.Take(late));
        store.Add("room again");
    }
}
