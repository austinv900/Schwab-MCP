using SchwabMcp.Server.Auth;
using SchwabMcp.Server.Options;

namespace SchwabMcp.UnitTests;

public sealed class SealerTests
{
    private sealed record Payload(string Value);
    private static Sealer With(byte fill) => new(new ServerOptions { TokenEncryptionKey = [.. Enumerable.Repeat(fill, 32)] });
    private readonly Sealer _sealer = With(1);

    [Fact]
    public void Opens_only_with_the_same_key_and_purpose()
    {
        var text = _sealer.Seal(new Payload("hello"), "a");
        Assert.Equal("hello", _sealer.Open<Payload>(text, "a")!.Value);
        Assert.Null(_sealer.Open<Payload>(text, "b"));
        Assert.Null(With(2).Open<Payload>(text, "a"));
        Assert.NotEqual(text, _sealer.Seal(new Payload("hello"), "a"));
    }

    [Fact]
    public void Any_changed_character_is_detected()
    {
        var text = _sealer.Seal(new Payload("hello"), "a");
        for (var i = 0; i < text.Length - 1; i++)
            Assert.Null(_sealer.Open<Payload>(text[..i] + (text[i] == 'A' ? 'B' : 'A') + text[(i + 1)..], "a"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAAA")]
    [InlineData("not base64 !!")]
    public void Rubbish_is_refused(string? text) => Assert.Null(_sealer.Open<Payload>(text, "a"));

    [Fact]
    public void Oversized_input_is_refused() => Assert.Null(_sealer.Open<Payload>(new string('A', 40_000), "a"));

    [Fact]
    public void Fingerprints_are_stable_and_separate_by_purpose_and_key()
    {
        Assert.Equal(_sealer.Fingerprint("x", "a"), _sealer.Fingerprint("x", "a"));
        Assert.NotEqual(_sealer.Fingerprint("x", "a"), _sealer.Fingerprint("x", "b"));
        Assert.NotEqual(_sealer.Fingerprint("x", "a"), With(2).Fingerprint("x", "a"));
        Assert.NotEqual(Sealer.NewSecret(), Sealer.NewSecret());
    }
}
