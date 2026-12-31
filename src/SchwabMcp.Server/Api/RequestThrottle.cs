using System.Threading.RateLimiting;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Api;

/// <summary>Keeps each user under Schwab's request limit. Users have their own Schwab apps, so each gets their own allowance.</summary>
public sealed class RequestThrottle(ServerOptions options) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(user =>
        RateLimitPartition.GetTokenBucketLimiter(user, _ => new TokenBucketRateLimiterOptions
        {
            // Allow half the minute's requests at once and refill the rest steadily, so no 60-second window goes over.
            TokenLimit = Math.Max(1, options.RequestsPerMinute / 2),
            TokensPerPeriod = 1,
            ReplenishmentPeriod = TimeSpan.FromMinutes(1) / Math.Max(1, options.RequestsPerMinute / 2),
            QueueLimit = 200,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            AutoReplenishment = true,
        }));

    public async Task WaitAsync(string userId, CancellationToken ct)
    {
        using var lease = await _limiter.AcquireAsync(userId, 1, ct);
        if (!lease.IsAcquired) throw new SchwabApiException("Too many requests are waiting for Schwab. Try again in a minute.");
    }

    public void Dispose() => _limiter.Dispose();
}
