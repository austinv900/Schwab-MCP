using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace SchwabMcp.FakeSchwab;

public sealed record FakeCall(string Method, string Path, string Query, string? User, JsonNode? Body);

/// <summary>Return null to fall through to the normal behaviour.</summary>
public delegate Task<IResult?> FakeOverride(HttpContext context, FakeCall call);

public sealed class FakeAccount(string number, string hash)
{
    public string Number { get; } = number;
    public string Hash { get; } = hash;
    public decimal Cash { get; set; } = 50_000;
    public List<JsonObject> Positions { get; } = [];
    public List<JsonObject> Orders { get; } = [];
    public List<JsonObject> Transactions { get; } = [];

    public FakeAccount Hold(string symbol, string type, decimal quantity, decimal averagePrice, decimal price, string? underlying = null)
    {
        var multiplier = type == "OPTION" ? 100 : 1;
        Positions.Add(new JsonObject
        {
            ["shortQuantity"] = quantity < 0 ? -quantity : 0, ["longQuantity"] = quantity > 0 ? quantity : 0, ["averagePrice"] = averagePrice,
            ["marketValue"] = quantity * price * multiplier, ["currentDayProfitLoss"] = quantity * multiplier, ["currentDayProfitLossPercentage"] = 0.5m,
            [quantity < 0 ? "shortOpenProfitLoss" : "longOpenProfitLoss"] = (price - averagePrice) * quantity * multiplier, ["maintenanceRequirement"] = Math.Abs(quantity * price * multiplier) * 0.3m,
            ["instrument"] = new JsonObject { ["assetType"] = type, ["symbol"] = symbol, ["underlyingSymbol"] = underlying, ["cusip"] = "000000000" },
        });
        return this;
    }
}

public sealed class FakeUser(string name, string customerId, params FakeAccount[] accounts)
{
    public string Name { get; } = name;
    public string CustomerId { get; } = customerId;
    public string AppKey => "app-" + Name;
    public string AppSecret => "secret-" + Name;
    public List<FakeAccount> Accounts { get; } = [.. accounts];
}

public sealed class FakeState
{
    public List<FakeUser> Users { get; } =
    [
        new("alice", "CUST-ALICE",
            new FakeAccount("11112345", "HASHALICE1").Hold("AAPL", "EQUITY", 100, 150, 200).Hold("MSFT", "EQUITY", 10, 300, 400)),
        new("bob", "CUST-BOB", new FakeAccount("22226789", "HASHBOB1"), new FakeAccount("22229999", "HASHBOB2")),
    ];

    public ConcurrentDictionary<string, (FakeUser User, string AppKey, string Redirect)> Codes { get; } = new();
    public ConcurrentDictionary<string, FakeUser> AccessTokens { get; } = new();
    public ConcurrentDictionary<string, (FakeUser User, string AppKey)> RefreshTokens { get; } = new();
    public ConcurrentDictionary<string, FakeOverride> Overrides { get; } = new();
    public ConcurrentQueue<FakeCall> Calls { get; } = new();
    public ConcurrentDictionary<string, decimal> Prices { get; } = new(new Dictionary<string, decimal>
    {
        ["AAPL"] = 200, ["MSFT"] = 400, ["SPY"] = 600, ["TSLA"] = 250, ["F"] = 10, ["$SPX"] = 6000, ["/ES"] = 6010,
    });
    public ConcurrentDictionary<string, List<JsonObject>> Candles { get; } = new();
    public int AccessTokenSeconds { get; set; } = 1800;
    public int RefreshCount;
    private long _nextOrder = 1_000_000;
    public long NextOrderId() => Interlocked.Increment(ref _nextOrder);

    public FakeUser this[string name] => Users.Single(u => u.Name == name);
    public IEnumerable<FakeCall> CallsTo(string method, string pathPart) => Calls.Where(c => c.Method == method && c.Path.Contains(pathPart, StringComparison.Ordinal));

    /// <summary>Overrides "METHOD /path". The path may end in * to match a prefix.</summary>
    public void On(string route, FakeOverride reply) => Overrides[route] = reply;
    public void On(string route, int status, string json = "{}") =>
        On(route, (_, _) => Task.FromResult<IResult?>(Results.Content(json, "application/json", statusCode: status)));
}
