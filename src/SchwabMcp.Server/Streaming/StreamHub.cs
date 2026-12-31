using System.Collections.Concurrent;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Streaming;

/// <summary>Holds one stream per user, opened on first use and closed when unused for a while.</summary>
public sealed class StreamHub(SchwabHttp http, SchwabLogin login, ServerOptions options, TimeProvider time, ILogger<StreamHub> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, UserStream> _streams = new();
    public int Open => _streams.Count;

    public UserStream For(string userId) => _streams.GetOrAdd(userId, id => new UserStream(id, http, login, time, logger));

    public async Task CloseAsync(string userId)
    {
        if (_streams.TryRemove(userId, out var s)) await s.DisposeAsync();
    }

    public async Task CloseIdleAsync()
    {
        foreach (var (user, s) in _streams)
            if (time.GetUtcNow() - s.LastUsed > options.StreamIdleTimeout) await CloseAsync(user);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(options.StreamIdleTimeout.TotalSeconds / 4, 1, 30)), time);
        try { while (await timer.WaitForNextTickAsync(ct)) await CloseIdleAsync(); }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        foreach (var user in _streams.Keys) await CloseAsync(user);
    }
}
