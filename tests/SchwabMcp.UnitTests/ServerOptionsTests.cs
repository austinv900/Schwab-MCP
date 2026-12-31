using Microsoft.Extensions.Configuration;
using SchwabMcp.Server.Options;

namespace SchwabMcp.UnitTests;

public sealed class ServerOptionsTests
{
    private static readonly string Key = Convert.ToBase64String(new byte[32]);

    private static ServerOptions Read(params (string Name, string? Value)[] values)
    {
        var all = new Dictionary<string, string?> { ["TOKEN_ENCRYPTION_KEY"] = Key };
        foreach (var (k, v) in values) all[k] = v;
        return ServerOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(all).Build());
    }

    [Fact]
    public void Defaults_do_not_trade()
    {
        var o = Read();
        Assert.False(o.CanTrade);
        Assert.False(o.AllowUndefinedRisk);
        Assert.Equal(("https://api.schwabapi.com", "http://localhost:8080/schwab/callback"), (o.SchwabUrl, o.CallbackUrl));
    }

    [Fact]
    public void Trading_needs_a_limit_or_an_explicit_none()
    {
        Assert.Equal((true, 250.5m), (Read(("MAX_ORDER_COST_USD", "250.50")).CanTrade, Read(("MAX_ORDER_COST_USD", "250.50")).MaxOrderCostUsd));
        var none = Read(("MAX_ORDER_COST_USD", "None"));
        Assert.True(none.CanTrade);
        Assert.Null(none.MaxOrderCostUsd);
        Assert.False(Read(("MAX_ORDER_COST_USD", " ")).CanTrade);
        Assert.False(Read(("MAX_ORDER_COST_USD", "100"), ("READ_ONLY", "yes")).CanTrade);
    }

    [Theory]
    [InlineData("TOKEN_ENCRYPTION_KEY", null)]
    [InlineData("TOKEN_ENCRYPTION_KEY", "short")]
    [InlineData("TOKEN_ENCRYPTION_KEY", "AAAA")]
    [InlineData("MAX_ORDER_COST_USD", "0")]
    [InlineData("MAX_ORDER_COST_USD", "-1")]
    [InlineData("MAX_ORDER_COST_USD", "1,000")]
    [InlineData("MAX_ORDER_COST_USD", "unlimited")]
    [InlineData("READ_ONLY", "ture")]
    [InlineData("ALLOW_UNDEFINED_RISK", "maybe")]
    [InlineData("SCHWAB_API_URL", "api.schwabapi.com")]
    [InlineData("SCHWAB_API_URL", "ftp://x")]
    [InlineData("PUBLIC_BASE_URL", "https://x.example/?a=b")]
    [InlineData("ACCESS_TOKEN_MINUTES", "0")]
    [InlineData("REFRESH_TOKEN_DAYS", "366")]
    [InlineData("LOGIN_ATTEMPTS_PER_MINUTE", "x")]
    [InlineData("REQUESTS_PER_MINUTE", "0")]
    [InlineData("STREAM_IDLE_SECONDS", "1.5")]
    [InlineData("ALERT_INTERVAL_SECONDS", "0")]
    [InlineData("ORDER_CHECK_SECONDS", "1")]
    [InlineData("ALLOWED_WEBHOOK_HOSTS", "*.example.com")]
    [InlineData("ALLOWED_WEBHOOK_HOSTS", "https://example.com/path")]
    [InlineData("ALLOWED_WEBHOOK_HOSTS", "ftp://example.com")]
    [InlineData("ALLOWED_WEBHOOK_HOSTS", "https://user@example.com")]
    public void Invalid_settings_stop_startup_and_are_named(string name, string? value) =>
        Assert.Contains(name, Assert.Throws<InvalidOperationException>(() => Read((name, value))).Message);

    [Fact]
    public void Public_servers_need_https_and_a_list_of_app_keys()
    {
        Assert.Contains("https", Assert.Throws<InvalidOperationException>(() => Read(("PUBLIC_BASE_URL", "http://mcp.example"), ("ALLOWED_APP_KEYS", "a"))).Message);
        Assert.Contains("ALLOWED_APP_KEYS", Assert.Throws<InvalidOperationException>(() => Read(("PUBLIC_BASE_URL", "https://mcp.example"))).Message);
        var o = Read(("PUBLIC_BASE_URL", "https://mcp.example/"), ("ALLOWED_APP_KEYS", "a, b"));
        Assert.Equal("https://mcp.example/schwab/callback", o.CallbackUrl);
        Assert.Equal(["a", "b"], o.AllowedAppKeys.Order());
    }

    [Fact]
    public void Secrets_are_not_repeated_in_error_messages()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Read(("TOKEN_ENCRYPTION_KEY", "my-secret-key")));
        Assert.DoesNotContain("my-secret-key", ex.Message);
    }
}
