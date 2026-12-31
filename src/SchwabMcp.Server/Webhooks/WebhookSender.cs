using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Webhooks;

/// <summary>Delivers queued messages, signed as described at standardwebhooks.com.</summary>
public sealed class WebhookSender(WebhookStore store, IHttpClientFactory clients, ServerOptions options, TimeProvider time, ILogger<WebhookSender> logger) : BackgroundService
{
    public const string ClientName = "webhooks";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await SendDueAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Sending webhooks failed"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task SendDueAsync(CancellationToken ct)
    {
        var due = store.Due();
        if (due.Count == 0) return;
        var hooks = store.All().ToDictionary(h => h.Id);
        await Parallel.ForEachAsync(due.GroupBy(d => d.WebhookId), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (group, token) =>
        {
            foreach (var d in group)
            {
                if (!hooks.TryGetValue(group.Key, out var hook)) { store.Finish(d with { Attempts = int.MaxValue }, false); continue; }
                var problem = await SendAsync(hook, d.EventId, d.Body, token);
                if (!store.Finish(d, problem is null)) logger.LogWarning("Gave up on an event for webhook {Webhook}: {Problem}", hook.Id, problem);
                // The rest would probably fail too, and waiting for each would hold up everyone else.
                if (problem is not null) break;
            }
        });
    }

    /// <summary>Returns what went wrong, or null.</summary>
    public async Task<string?> SendAsync(Webhook hook, string eventId, string body, CancellationToken ct)
    {
        var problem = await PostAsync(hook, eventId, body, ct);
        store.Record(hook.Id, problem ?? "delivered");
        return problem;
    }

    private async Task<string?> PostAsync(Webhook hook, string eventId, string body, CancellationToken ct)
    {
        if (!IsAllowed(hook.Url)) return "This server no longer allows that address.";
        var timestamp = time.GetUtcNow().ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, hook.Url) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("webhook-id", eventId);
        request.Headers.Add("webhook-timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("webhook-signature", Sign(hook.Secret, eventId, timestamp, body));
        foreach (var (name, value) in hook.Headers) request.Headers.TryAddWithoutValidation(name, value);
        try
        {
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode ? null : $"The address answered {(int)response.StatusCode}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return ex is OperationCanceledException ? "The address did not answer in time." : "The address could not be reached.";
        }
    }

    public static string Sign(string secret, string eventId, long timestamp, string body) =>
        "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret["whsec_".Length..]), Encoding.UTF8.GetBytes($"{eventId}.{timestamp}.{body}")));

    /// <summary>Without this list, anyone who can sign in could make the server call addresses inside its own network.</summary>
    public bool IsAllowed(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.UserInfo.Length == 0 && u.Scheme is "https" or "http" && options.AllowedWebhookHosts.Contains(u.GetLeftPart(UriPartial.Authority));
}
