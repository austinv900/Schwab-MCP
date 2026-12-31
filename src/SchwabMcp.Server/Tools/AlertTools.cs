using System.ComponentModel;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Alerts;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Tools;

/// <summary>Alerts kept and checked by this server. They are separate from the ones in thinkorswim.</summary>
[McpServerToolType]
public sealed class AlertTools(AlertStore store, AlertChecker checker, MarketData market, ICurrentUser user, ServerOptions options, TimeProvider time)
{
    [McpServerTool(Name = "create_alert", Destructive = false)]
    [Description("Watches a symbol in the background and triggers once when every condition is true. Read triggered alerts with get_triggered_alerts. It only watches: it never places orders. Checking pauses when the Schwab login ends.")]
    public Task<string> CreateAlert(string symbol, [Description("Like 'price > 200', 'rsi(14) < 30' or 'price crosses above sma(50)'. See list_studies.")] string[] conditions,
        [Description("Candles that studies use: 1m to 1mo.")] string interval = "1d", [Description("A reminder of what this is for.")] string? note = null,
        [Description("An https address to notify as well. Only hosts allowed by this server.")] string? webhook = null,
        [Description("Last day, like 2027-03-31. 90 days if left out.")] string? expires = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var s = ToolSupport.Symbol(symbol);
        var parsed = Screener.Conditions(conditions);
        var i = Interval.Parse(interval);
        if (parsed.Any(c => c.NeedsCandles) && (s[0] == '/' || OptionSymbol.Parse(s) is not null)) throw new ArgumentException("Schwab has no price history for options and futures, so their alerts can only use quote fields such as price.");
        if (note?.Length > 200) throw new ArgumentException("'note' can have at most 200 characters.");
        if (webhook is not null && !checker.IsAllowed(webhook))
            throw new ArgumentException(options.AllowedAlertHosts.Count == 0 ? "This server doesn't allow webhooks. Its owner can allow hosts with ALLOWED_ALERT_HOSTS."
                : $"The webhook must be an https address on one of these hosts: {string.Join(", ", options.AllowedAlertHosts)}.");
        var today = MarketTime.Day(time.GetUtcNow());
        var last = ToolSupport.ParseDay(expires, "expires") ?? today.AddDays(90);
        if (last < today || last > today.AddYears(1)) throw new ArgumentException("'expires' must be from today to a year ahead.");
        var quote = await market.GetQuoteAsync(s, ct);
        var alert = store.Create(user.UserId, new AlertDefinition(s, [.. parsed.Select(c => c.ToString())], i.Name, note, webhook, MarketTime.At(last.AddDays(1), default)));
        return new { created = View(alert), current_price = quote.Price, checked_every_seconds = options.AlertInterval.TotalSeconds };
    });

    private static object View(Alert a) => new
    {
        id = a.Id, symbol = a.Definition.Symbol, conditions = a.Definition.Conditions, interval = a.Definition.Interval, status = a.Status, note = a.Definition.Note, webhook = a.Definition.Webhook is null ? (bool?)null : true,
        created = a.Created, last_checked = a.Checked, triggered = a.Triggered, expires = a.Definition.Expires, message = a.Message,
    };

    [McpServerTool(Name = "list_alerts", ReadOnly = true)]
    [Description("The user's alerts on this server.")]
    public Task<string> ListAlerts([Description("active, triggered, expired, failed or all.")] string status = "active") => ToolSupport.Run(() =>
    {
        var wanted = ToolSupport.Choice(status, "status", "ACTIVE", "TRIGGERED", "EXPIRED", "FAILED", "ALL").ToLowerInvariant();
        return Task.FromResult<object?>(new { alerts = store.List(user.UserId, wanted == "all" ? null : wanted).Select(View) });
    });

    [McpServerTool(Name = "get_triggered_alerts", ReadOnly = true)]
    [Description("Alerts that have triggered, newest first.")]
    public Task<string> GetTriggeredAlerts([Description("Only after this ISO-8601 time.")] string? since = null) => ToolSupport.Run(() =>
    {
        var after = ToolSupport.ParseDate(since, "since");
        return Task.FromResult<object?>(new { alerts = store.List(user.UserId, "triggered").Where(a => after is null || a.Triggered > after).Select(View) });
    });

    [McpServerTool(Name = "delete_alert", Destructive = true)]
    [Description("Deletes an alert.")]
    public Task<string> DeleteAlert(long id) => ToolSupport.Run(() =>
        Task.FromResult<object?>(store.Delete(user.UserId, id) ? new { deleted = id } : throw new ArgumentException($"There is no alert {id}.")));
}
