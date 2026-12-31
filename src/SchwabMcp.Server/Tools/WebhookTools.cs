using System.ComponentModel;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Webhooks;

namespace SchwabMcp.Server.Tools;

/// <summary>Lets a bot be called when something happens, instead of asking again and again.</summary>
[McpServerToolType]
public sealed class WebhookTools(WebhookStore store, WebhookSender sender, OrderWatcher watcher, ICurrentUser user, ServerOptions options)
{
    [McpServerTool(Name = "register_webhook", Destructive = false, Idempotent = true)]
    [Description("Calls an address with a signed POST when something happens. Registering the same address again replaces its events, headers and secret. The secret is only shown here. " +
        "Events: order.placed, order.partially_filled, order.filled, order.canceled, order.rejected, order.expired, order.replaced, alert.triggered, login.ending, login.ended. order.* and * stand for several.")]
    public Task<string> RegisterWebhook([Description("Where to send events. Only addresses this server's owner allowed.")] string url, [Description("Like ['order.filled', 'order.rejected'].")] string[] events,
        [Description("Extra headers for the bot's own login, like {'Authorization': 'Bearer abc'}. Stored encrypted and not shown again.")] Dictionary<string, string>? headers = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        if (options.AllowedWebhookHosts.Count == 0) throw new ArgumentException("This server doesn't allow webhooks. Its owner can allow addresses with ALLOWED_WEBHOOK_HOSTS.");
        if (url.Length > 2000 || !sender.IsAllowed(url)) throw new ArgumentException($"The address must start with one of: {string.Join(", ", options.AllowedWebhookHosts)}.");
        var hook = await watcher.RegisterAsync(user.UserId, url, WebhookEvents.Parse(events), WebhookHeaders.Check(headers), ct);
        return new
        {
            id = hook.Id, events = hook.Events, headers = hook.Headers.Keys, secret = hook.Secret,
            how_to_verify = "Check the webhook-signature header as described at standardwebhooks.com. An event can arrive twice, always with the same webhook-id. Answer with a 2xx status within 10 seconds.",
            orders_checked_every_seconds = hook.WantsOrders ? options.OrderCheckInterval.TotalSeconds : (double?)null,
        };
    });

    [McpServerTool(Name = "list_webhooks", ReadOnly = true)]
    [Description("The user's webhooks, and whether the last call to each worked.")]
    public Task<string> ListWebhooks() => ToolSupport.Run(() => Task.FromResult<object?>(new
    {
        // The rest of an address often contains a secret.
        webhooks = store.List(user.UserId).Select(h => new { id = h.Id, host = new Uri(h.Url).Authority, events = h.Events, headers = h.Headers.Keys, created = h.Created, last_attempt = h.LastAttempt, last_result = h.LastResult, waiting = store.Waiting(h.Id) }),
        available_events = WebhookEvents.All.Select(e => new { name = e.Name, sent_when = e.When }),
    }));

    [McpServerTool(Name = "test_webhook", Destructive = false)]
    [Description("Sends a webhook.test event right away and reports whether it arrived.")]
    public Task<string> TestWebhook(string id, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var hook = store.List(user.UserId).FirstOrDefault(h => h.Id == id) ?? throw new ArgumentException($"There is no webhook '{id}'.");
        var (eventId, body) = store.Compose(new WebhookEvent("webhook.test", "This is a test from schwab-mcp.", null));
        var problem = await sender.SendAsync(hook, eventId, body, ct);
        return new { delivered = problem is null, problem };
    });

    [McpServerTool(Name = "delete_webhook", Destructive = true)]
    [Description("Stops calling an address. Events still waiting for it are dropped.")]
    public Task<string> DeleteWebhook(string id) => ToolSupport.Run(() =>
        Task.FromResult<object?>(store.Delete(user.UserId, id) ? new { deleted = id } : throw new ArgumentException($"There is no webhook '{id}'.")));
}
