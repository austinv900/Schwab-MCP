namespace SchwabMcp.FakeSchwab;

/// <summary>Runs the stand-in by itself: dotnet run --project tests/SchwabMcp.FakeSchwab [port] [listen address]</summary>
internal static class Entry
{
    private static async Task Main(string[] args)
    {
        await using var fake = await FakeSchwabServer.StartAsync(args.Length > 0 ? int.Parse(args[0]) : 9000, args.Length > 1 ? args[1] : "127.0.0.1", args.Length > 2 ? args[2] : null);
        Console.WriteLine($"Fake Schwab on {fake.Url}. Sign in with app key 'app-alice' and secret 'secret-alice' (or bob).");
        await Task.Delay(Timeout.Infinite);
    }
}
