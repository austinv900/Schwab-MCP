using System.Net;

namespace SchwabMcp.Server.Api;

public class SchwabApiException(string message, HttpStatusCode? status = null, bool outcomeUnknown = false, Exception? inner = null)
    : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;

    /// <summary>True when a write may have taken effect even though it failed (timeout, dropped connection, 5xx).</summary>
    public bool OutcomeUnknown { get; } = outcomeUnknown;
}

/// <summary>The user has to go through Schwab's login page again.</summary>
public sealed class SignedOutException()
    : SchwabApiException("The Schwab login has ended (Schwab ends every login after 7 days). Reconnect this server in your MCP client to sign in again.");
