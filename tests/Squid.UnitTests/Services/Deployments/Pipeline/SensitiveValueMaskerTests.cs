using System;
using Squid.Core.Services.DeploymentExecution.Lifecycle;

namespace Squid.UnitTests.Services.Deployments.Pipeline;

public class SensitiveValueMaskerTests
{
    [Fact]
    public void Mask_ReplacesKnownSensitiveValues()
    {
        var masker = new SensitiveValueMasker(new[] { "my-secret-token" });

        var result = masker.Mask("Connecting with token my-secret-token to server");

        result.ShouldBe($"Connecting with token {SensitiveValueMasker.MaskToken} to server");
    }

    [Fact]
    public void Mask_ReplacesMultipleDistinctValues()
    {
        var masker = new SensitiveValueMasker(new[] { "password123", "api-key-xyz" });

        var result = masker.Mask("auth=password123 key=api-key-xyz");

        result.ShouldBe($"auth={SensitiveValueMasker.MaskToken} key={SensitiveValueMasker.MaskToken}");
    }

    [Fact]
    public void Mask_ReplacesMultipleOccurrencesOfSameValue()
    {
        var masker = new SensitiveValueMasker(new[] { "secret" });

        var result = masker.Mask("first secret then secret again");

        result.ShouldBe($"first {SensitiveValueMasker.MaskToken} then {SensitiveValueMasker.MaskToken} again");
    }

    [Fact]
    public void Mask_LongerValuesReplacedFirst_PreventsPartialMatch()
    {
        var masker = new SensitiveValueMasker(new[] { "pass", "password123" });

        var result = masker.Mask("using password123 here");

        result.ShouldBe($"using {SensitiveValueMasker.MaskToken} here");
    }

    [Fact]
    public void Mask_IgnoresValuesShort()
    {
        var masker = new SensitiveValueMasker(new[] { "ab", "env", "dev", "api", "", " ", null });

        masker.ValueCount.ShouldBe(0);
        masker.Mask("ab env dev api test").ShouldBe("ab env dev api test");
    }

    // === a value over several lines, in a log that is masked line by line ===

    private const string Key = "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0B\r\nAQEFAASC\n-----END PRIVATE KEY-----\n";

    [Theory]
    [InlineData("MIIEvQIBADANBgkqhkiG9w0B", SensitiveValueMasker.MaskToken)]
    [InlineData("  | AQEFAASC", "  | " + SensitiveValueMasker.MaskToken)]
    [InlineData("{\"key\":\"-----BEGIN PRIVATE KEY-----\\nMIIEvQIBADANBgkqhkiG9w0B\\n\"}", "{\"key\":\"-----BEGIN PRIVATE KEY-----\\n" + SensitiveValueMasker.MaskToken + "\\n\"}")]
    [InlineData("-----END PRIVATE KEY-----", "-----END PRIVATE KEY-----")]
    public void Mask_ReplacesEachLineOfAKey(string line, string expected) => new SensitiveValueMasker([Key]).Mask(line).ShouldBe(expected);

    [Theory]
    [InlineData("}", "}")]
    [InlineData("data:", "data:")]
    [InlineData("hunter2", SensitiveValueMasker.MaskToken)]
    public void Mask_LeavesTheLinesOfAValueThatSayNothing(string line, string expected) => new SensitiveValueMasker(["{\ndata:\nhunter2\n}"]).Mask(line).ShouldBe(expected);

    [Fact]
    public void Mask_ReplacesAValueOfSeveralLinesAsAWholeFirst()
    {
        var masker = new SensitiveValueMasker(["first-line\nsecond-line"]);

        masker.Mask("got first-line\nsecond-line.").ShouldBe($"got {SensitiveValueMasker.MaskToken}.");
        masker.ValueCount.ShouldBe(1);
    }

    [Theory]
    [InlineData("hunter2")]
    [InlineData("two\nlines")]
    [InlineData("pässword")]
    public void Mask_ReplacesTheBase64FormGivenToScripts(string value)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));

        new SensitiveValueMasker([value]).Mask($"NAME {encoded}").ShouldBe($"NAME {SensitiveValueMasker.MaskToken}");
    }

    [Fact]
    public void Mask_ReturnsOriginalWhenNoSensitiveValues()
    {
        var masker = new SensitiveValueMasker(Array.Empty<string>());

        masker.Mask("hello world").ShouldBe("hello world");
    }

    [Fact]
    public void Mask_ReturnsOriginalWhenTextIsNullOrEmpty()
    {
        var masker = new SensitiveValueMasker(new[] { "secret" });

        masker.Mask(null).ShouldBeNull();
        masker.Mask("").ShouldBe("");
    }

    [Fact]
    public void Mask_ReturnsOriginalWhenNoMatch()
    {
        var masker = new SensitiveValueMasker(new[] { "secret" });

        masker.Mask("nothing sensitive here").ShouldBe("nothing sensitive here");
    }

    [Fact]
    public void Mask_DeduplicatesValues()
    {
        var masker = new SensitiveValueMasker(new[] { "token", "token", "token" });

        masker.ValueCount.ShouldBe(1);
        masker.Mask("using token").ShouldBe($"using {SensitiveValueMasker.MaskToken}");
    }

    [Fact]
    public void Mask_HandlesSpecialRegexCharactersInValues()
    {
        var masker = new SensitiveValueMasker(new[] { "p@ss.w0rd+1" });

        masker.Mask("login with p@ss.w0rd+1 ok").ShouldBe($"login with {SensitiveValueMasker.MaskToken} ok");
    }

    [Fact]
    public void Mask_IsThreadSafe()
    {
        var masker = new SensitiveValueMasker(new[] { "secret-value" });

        Parallel.For(0, 100, _ =>
        {
            var result = masker.Mask("token=secret-value&key=secret-value");
            result.ShouldBe($"token={SensitiveValueMasker.MaskToken}&key={SensitiveValueMasker.MaskToken}");
        });
    }
}
