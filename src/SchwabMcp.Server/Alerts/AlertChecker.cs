using System.Collections.Concurrent;
using System.Net.Http.Json;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Storage;
using SchwabMcp.Server.Tools;

namespace SchwabMcp.Server.Alerts;

/// <summary>Tests active alerts in the background, using each user's own Schwab login while it lasts.</summary>
public sealed class AlertChecker(AlertStore alerts, ConnectionStore connections, SchwabHttp http, AccountCache accounts, IHttpClientFactory clients, ServerOptions options, TimeProvider time, ILogger<AlertChecker> logger) : BackgroundService
{
    public const string ClientName = "alerts";
    // Studies move slowly compared with the check interval, so their candles are reused to save requests.
    private static readonly TimeSpan CandleAge = TimeSpan.FromMinutes(1), LongCandleAge = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<(string User, string Symbol, string Interval), (DateTimeOffset Loaded, int Warmup, StudyData Data)> _candles = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(options.AlertInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await CheckAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Checking alerts failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var old in _candles.Where(c => now - c.Value.Loaded > LongCandleAge).ToList()) _candles.TryRemove(old);
        var active = alerts.AllActive();
        foreach (var a in active.Where(a => a.Definition.Expires <= now)) alerts.Finish(a.Id, "expired", "Expired without triggering.");
        // Without a live login an alert just waits. It continues after the user signs in again.
        var users = active.Where(a => a.Definition.Expires > now).GroupBy(a => a.UserId).Where(g => connections.IsLoginLive(g.Key));
        await Parallel.ForEachAsync(users, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (group, token) =>
        {
            try { await CheckUserAsync(group.Key, [.. group], token); }
            // One user's trouble must not stop the others.
            catch (Exception ex) when (ex is SchwabApiException or ArgumentException) { logger.LogInformation("Alerts of user {User} could not be checked: {Reason}", group.Key, ex.Message); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Alerts of user {User} could not be checked", group.Key); }
        });
    }

    private async Task CheckUserAsync(string userId, List<Alert> mine, CancellationToken ct)
    {
        var api = new SchwabApi(http, new SignedInUser(userId, [Scopes.Read]), accounts);
        var market = new MarketData(api, time);
        var quotes = await market.GetQuotesAsync(mine.Select(a => a.Definition.Symbol), ct);
        foreach (var alert in mine)
        {
            var d = alert.Definition;
            if (quotes.Found.GetValueOrDefault(d.Symbol) is not { } quote) continue;
            var conditions = Screener.Conditions(d.Conditions);
            var snapshot = new Snapshot(quote);
            try
            {
                // Candles are only worth loading if the quote alone doesn't already say no.
                var simple = conditions.Where(c => c is { NeedsCandles: false, NeedsFundamentals: false }).All(c => c.Test(snapshot) is true);
                if (simple && conditions.Any(c => c.NeedsFundamentals))
                    snapshot = snapshot with { Fundamentals = (await MarketTools.FundamentalsAsync(api, [d.Symbol], ct)).GetValueOrDefault(d.Symbol)?["fundamental"] };
                if (simple && conditions.Any(c => c.NeedsCandles))
                    snapshot = snapshot with { Candles = await CandlesAsync(userId, market, d, conditions.Max(c => c.Warmup), ct) };
            }
            catch (ArgumentException ex) { alerts.Finish(alert.Id, "failed", ex.Message); continue; }
            alerts.MarkChecked(alert.Id);
            if (conditions.All(c => c.Test(snapshot) is true)) await TriggerAsync(alert, quote, ct);
        }
    }

    private async Task<StudyData> CandlesAsync(string userId, MarketData market, AlertDefinition d, int warmup, CancellationToken ct)
    {
        var interval = Interval.Parse(d.Interval);
        var key = (userId, d.Symbol, interval.Name);
        if (_candles.TryGetValue(key, out var c) && c.Warmup >= warmup && time.GetUtcNow() - c.Loaded < (interval.Intraday ? CandleAge : LongCandleAge)) return c.Data;
        var data = new StudyData(await market.GetCandlesAsync(d.Symbol, interval, null, null, Math.Min(2000, warmup + 5), false, ct), interval.BarsPerYear);
        _candles[key] = (time.GetUtcNow(), warmup, data);
        return data;
    }

    private async Task TriggerAsync(Alert alert, Quote quote, CancellationToken ct)
    {
        var d = alert.Definition;
        var text = $"{d.Symbol} at {quote.Price}: {string.Join(" and ", d.Conditions)}";
        if (!alerts.Finish(alert.Id, "triggered", text)) return;
        if (d.Webhook is not { } url) return;
        if (!IsAllowed(url)) { alerts.AddToMessage(alert.Id, "The webhook was not called: its host is no longer allowed."); return; }
        var message = d.Note is null ? text : $"{text} ({d.Note})";
        try
        {
            // Slack reads "text" and Discord reads "content".
            using var response = await clients.CreateClient(ClientName).PostAsJsonAsync(url, new { text = message, content = message, alert_id = alert.Id, symbol = d.Symbol, price = quote.Price, conditions = d.Conditions, note = d.Note, time = time.GetUtcNow() }, ct);
            if (!response.IsSuccessStatusCode) alerts.AddToMessage(alert.Id, $"The webhook answered {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            alerts.AddToMessage(alert.Id, "The webhook could not be reached.");
        }
    }

    /// <summary>Without this list, anyone who can create an alert could make the server call addresses inside its own network.</summary>
    public bool IsAllowed(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.UserInfo.Length == 0 && u.IsDefaultPort && options.AllowedAlertHosts.Contains(u.Host);
}
