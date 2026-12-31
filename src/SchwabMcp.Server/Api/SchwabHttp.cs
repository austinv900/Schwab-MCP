using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Api;

public sealed record SchwabResponse(JsonNode Json, string? Location);

/// <summary>Sends throttled, signed-in requests to Schwab. Reads are retried; anything that could trade is sent once.</summary>
public sealed class SchwabHttp(IHttpClientFactory clients, SchwabLogin login, RequestThrottle throttle, ServerOptions options, TimeProvider time)
{
    private const int MaxAttempts = 3;

    public async Task<SchwabResponse> SendAsync(string userId, HttpMethod method, string path, Query? query, JsonNode? body, CancellationToken ct)
    {
        var isRead = method == HttpMethod.Get;
        string? rejected = null;
        for (var attempt = 1; ; attempt++)
        {
            await throttle.WaitAsync(userId, ct);
            var token = await login.GetAccessTokenAsync(userId, rejected, ct);
            using var request = new HttpRequestMessage(method, options.SchwabUrl + path + query);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json");
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

            HttpStatusCode status;
            string text;
            string? location;
            TimeSpan? retryAfter;
            try
            {
                using var response = await clients.CreateClient(SchwabLogin.ClientName).SendAsync(request, ct);
                status = response.StatusCode;
                text = await response.Content.ReadAsStringAsync(ct);
                location = response.Headers.Location?.ToString();
                retryAfter = response.Headers.RetryAfter?.Delta;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                throw new SchwabApiException(ex is OperationCanceledException ? "Schwab did not answer in time." : "Could not reach Schwab.",
                    outcomeUnknown: !isRead, inner: ex);
            }

            if ((int)status is >= 200 and < 300) return new SchwabResponse(Parse(text, status, isRead), location);

            // 401 is decided before a request is processed, so one retry with a new token is safe even for orders.
            if (status == HttpStatusCode.Unauthorized)
            {
                if (rejected is not null) throw new SignedOutException();
                rejected = token;
                continue;
            }

            var retryable = isRead && status is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
            if (!isRead || !retryable || attempt >= MaxAttempts) throw Error(status, text, isRead);
            var delay = retryAfter is { } ra && ra > TimeSpan.Zero ? ra : TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
            await Task.Delay(delay < TimeSpan.FromSeconds(10) ? delay : TimeSpan.FromSeconds(10), time, ct);
        }
    }

    private static JsonNode Parse(string text, HttpStatusCode status, bool isRead)
    {
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        try { return JsonNode.Parse(text) ?? new JsonObject(); }
        catch (JsonException ex) { throw new SchwabApiException("Schwab returned a response that is not JSON.", status, !isRead, ex); }
    }

    private static SchwabApiException Error(HttpStatusCode status, string text, bool isRead)
    {
        if (status == HttpStatusCode.TooManyRequests)
            return new SchwabApiException("Schwab is limiting requests for this account. Wait a minute and try again." + (isRead ? "" : " Nothing was sent."), status);
        var message = JsonShaping.MaskIn(Describe(text));
        if (message.Length > 400) message = message[..400] + "…";
        return new SchwabApiException($"Schwab returned {(int)status} {status}: {message}", status, !isRead && (int)status >= 500);
    }

    // Schwab uses {"message"}, {"message","errors":["..."]} and {"errors":[{"title","detail"}]} depending on the endpoint.
    private static string Describe(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is JsonObject o)
            {
                List<string?> parts = [o.Str("message"), .. (o["errors"] as JsonArray ?? []).Select(e => e is JsonObject d ? d.Str("detail") ?? d.Str("title") : e?.ToString())];
                if (string.Join("; ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct()) is { Length: > 0 } joined) return joined;
            }
        }
        catch (JsonException) { }
        return "no details given";
    }
}
