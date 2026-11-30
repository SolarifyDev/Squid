using Squid.Core.Services.Identity;

namespace Squid.UnitTests.Services.Identity;

public sealed class UserAgentSanitizerTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 14_4)", "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_4)")]
    [InlineData("  curl/8.4.0  ", "curl/8.4.0")]
    [InlineData("curl/8.4.0\r\nX-Forged: yes", "curl/8.4.0X-Forged: yes")]
    [InlineData("tab\there\0nul\u001b[31mred", "tabherenul[31mred")]
    [InlineData("abc‮gpj.exe", "abcgpj.exe")]                    // right-to-left override (format char) cannot reorder the UI
    [InlineData("zero​width", "zerowidth")]
    [InlineData("lone\uD800surrogate", "lonesurrogate")]
    [InlineData("\r\n\t", null)]
    [InlineData("squid-cli/2.1 \U0001F680", "squid-cli/2.1 \U0001F680")]
    public void Sanitize(string raw, string expected)
    {
        UserAgentSanitizer.Sanitize(raw).ShouldBe(expected);
    }

    [Theory]
    [InlineData(UserAgentSanitizer.MaxLength - 1)]
    [InlineData(UserAgentSanitizer.MaxLength)]
    [InlineData(UserAgentSanitizer.MaxLength + 1)]
    [InlineData(UserAgentSanitizer.MaxLength * 10)]
    public void Sanitize_CutsToTheColumnLength(int length)
    {
        var sanitized = UserAgentSanitizer.Sanitize(new string('a', length));

        sanitized.Length.ShouldBe(Math.Min(length, UserAgentSanitizer.MaxLength));
    }

    [Fact]
    public void Sanitize_NeverSplitsASurrogatePairAtTheCut()
    {
        var raw = new string('a', UserAgentSanitizer.MaxLength - 1) + "\U0001F680";

        var sanitized = UserAgentSanitizer.Sanitize(raw);

        sanitized.ShouldBe(new string('a', UserAgentSanitizer.MaxLength - 1), customMessage: "a half pair would be invalid UTF-8 and fail the event insert");
    }

    [Fact]
    public void MaxLength_MatchesTheEventColumn()
    {
        // event.user_agent is character varying(512) (20260603_add_event_audit_stream.sql); the integration tests pin it against the live schema.
        UserAgentSanitizer.MaxLength.ShouldBe(512);
    }
}
