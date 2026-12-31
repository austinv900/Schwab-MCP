using System.Text.Json.Nodes;
using ModelContextProtocol;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Tools;

namespace SchwabMcp.UnitTests;

public sealed class ShapingTests
{
    [Fact]
    public void Prune_drops_empty_and_missing_values_and_masks_accounts()
    {
        var json = JsonNode.Parse("""
            {"a":null,"b":"","c":{},"d":[],"e":[null,{"x":""}],"f":-999.0,"g":0,"h":false,"accountNumber":12345678,"nested":{"accountNumber":"87654321","v":"-999"},"list":[1,-999]}
            """);
        Assert.Equal("""{"g":0,"h":false,"accountNumber":"****5678","nested":{"accountNumber":"****4321","v":"-999"},"list":[1]}""", JsonShaping.Prune(json)!.ToJsonString());
        Assert.Null(JsonShaping.Prune(null));
    }

    [Theory]
    [InlineData("12345678", "****5678")]
    [InlineData("1234", "****")]
    [InlineData("", "****")]
    public void Short_account_numbers_are_not_revealed(string number, string expected) => Assert.Equal(expected, JsonShaping.Mask(number));

    [Fact]
    public void Readers_tolerate_missing_and_wrongly_typed_values()
    {
        var j = JsonNode.Parse("""{"n":1.5,"s":"2.5","m":-999,"bad":"x","t":true,"ms":1700000000000,"o":[{"a":1},2],"e":1E3}""");
        Assert.Equal((1.5m, 2.5m, null, null, 1000m), (j.Dec("n"), j.Dec("s"), j.Dec("m"), j.Dec("bad"), j.Dec("e")));
        Assert.Equal(((bool?)true, null, null), (j.Flag("t"), j.Flag("n"), j.Flag("none")));
        Assert.Equal(2023, j.Millis("ms")!.Value.Year);
        Assert.Null(j.Millis("none"));
        Assert.Single(j.Items("o"));
        Assert.Empty(j.Items("n"));
        Assert.Null(((JsonNode?)null).Str("x"));
        Assert.Null(JsonNode.Parse("[1]").Dec("x"));
    }

    [Fact]
    public void Queries_are_escaped_and_skip_nulls()
    {
        var q = new Query { { "a", null }, { "b", "x&y=z" }, { "c", new[] { "1", "2" } }, { "d", true }, { "e", 1.5m }, { "f", new DateOnly(2027, 1, 2) }, { "g", new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)) } };
        Assert.Equal("?b=x%26y%3Dz&c=1%2C2&d=true&e=1.5&f=2027-01-02&g=2027-01-02T02%3A04%3A05.000Z", q.ToString());
        Assert.Equal("", new Query().ToString());
    }

    [Fact]
    public async Task Unknown_outcomes_tell_the_model_to_check_first()
    {
        var ex = await Assert.ThrowsAsync<McpException>(() => ToolSupport.Run(() => throw new SchwabApiException("Dropped.", outcomeUnknown: true)));
        Assert.Contains("outcome is unknown", ex.Message);
        Assert.Equal("Plain.", (await Assert.ThrowsAsync<McpException>(() => ToolSupport.Run(() => throw new SchwabApiException("Plain.")))).Message);
        // Anything unexpected keeps its type, so the SDK hides its message from the client.
        await Assert.ThrowsAsync<InvalidOperationException>(() => ToolSupport.Run(() => throw new InvalidOperationException("internal")));
    }

    [Fact]
    public void Inputs_are_checked()
    {
        Assert.Equal(["AAPL", "BRK/B"], ToolSupport.Symbols([" aapl", "AAPL", "brk/b"], 5));
        Assert.Throws<ArgumentException>(() => ToolSupport.Symbols([], 5));
        Assert.Throws<ArgumentException>(() => ToolSupport.Symbols(null, 5));
        Assert.Throws<ArgumentException>(() => ToolSupport.Symbols(["A", "B"], 1));
        foreach (var bad in new[] { "", " ", "A,B", "A?x", "A&b", "A\nB", new string('A', 41) }) Assert.Throws<ArgumentException>(() => ToolSupport.Symbol(bad));
        Assert.Equal("GOOD_TILL_CANCEL", ToolSupport.Choice("good-till cancel", "duration", "DAY", "GOOD_TILL_CANCEL"));
        Assert.Throws<ArgumentException>(() => ToolSupport.Choice("x", "duration", "DAY"));
        Assert.Equal("123", ToolSupport.Id(" 123 ", "id"));
        foreach (var bad in new[] { "", "1/2", "../1", "x" }) Assert.Throws<ArgumentException>(() => ToolSupport.Id(bad, "id"));
        Assert.Equal(new DateOnly(2027, 1, 31), ToolSupport.ParseDay("2027-01-31", "d"));
        Assert.Null(ToolSupport.ParseDay(null, "d"));
        Assert.Throws<ArgumentException>(() => ToolSupport.ParseDay("31/01/2027", "d"));
        Assert.Throws<ArgumentException>(() => ToolSupport.ParseDate("later", "d"));
    }
}
