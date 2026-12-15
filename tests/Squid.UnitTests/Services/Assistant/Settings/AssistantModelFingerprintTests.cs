using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantModelFingerprintTests
{
    private static ModelConnection Connection(string endpoint = "https://a.example", string key = "k", string model = "m") => new(endpoint, key, model, TimeSpan.FromSeconds(1));

    [Fact]
    public void SameConfig_SameFingerprint_AndTheTimeoutDoesNotMatter()
    {
        AssistantModelFingerprint.Compute("f", Connection()).ShouldBe(AssistantModelFingerprint.Compute("f", Connection() with { RequestTimeout = TimeSpan.FromMinutes(9) }));
    }

    [Theory]
    [InlineData("other", "https://a.example", "k", "m")]
    [InlineData("f", "https://b.example", "k", "m")]
    [InlineData("f", "https://a.example", "k2", "m")]
    [InlineData("f", "https://a.example", "k", "m2")]
    [InlineData("f", "https://a.example", null, "m")]
    public void AnyChange_InvalidatesTheFingerprint(string format, string endpoint, string key, string model)
    {
        AssistantModelFingerprint.Compute(format, Connection(endpoint, key, model)).ShouldNotBe(AssistantModelFingerprint.Compute("f", Connection()));
    }

    [Fact]
    public void TheFingerprint_DoesNotContainTheKey()
    {
        AssistantModelFingerprint.Compute("f", Connection(key: "test-key-not-real")).ShouldNotContain("test-key-not-real");
    }
}
