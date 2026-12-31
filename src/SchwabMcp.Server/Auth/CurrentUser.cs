namespace SchwabMcp.Server.Auth;

/// <summary>The person behind the current request. Everything that touches user data takes its identity from here.</summary>
public interface ICurrentUser
{
    string UserId { get; }
    IReadOnlyCollection<string> Scopes { get; }
    /// <summary>A limit this person chose at sign-in. The server's own limit applies as well.</summary>
    decimal? MaxOrderCost { get; }
}

public sealed record SignedInUser(string UserId, IReadOnlyCollection<string> Scopes, decimal? MaxOrderCost = null) : ICurrentUser;

/// <summary>
/// Reads the user that <see cref="SchwabAuthHandler"/> attached to this very request.
/// The transport is stateless, so there is no session through which one caller could reach another's data.
/// </summary>
public sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    internal static readonly object ItemKey = new();

    private ICurrentUser User => accessor.HttpContext?.Items[ItemKey] as SignedInUser
        ?? throw new InvalidOperationException("No signed-in user on this request.");

    public string UserId => User.UserId;
    public IReadOnlyCollection<string> Scopes => User.Scopes;
    public decimal? MaxOrderCost => User.MaxOrderCost;
}
