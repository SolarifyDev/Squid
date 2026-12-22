using System.Text;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Authentication.TwoFactor;

public sealed class TotpFactorProviderTests
{
    // RFC 6238 Appendix B SHA-1 test secret: ASCII "12345678901234567890" (20 bytes)
    private const string Rfc6238SecretBase32 = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
    private static readonly byte[] Rfc6238SecretBytes = Encoding.ASCII.GetBytes("12345678901234567890");

    private readonly TotpFactorProvider _provider = new();

    [Fact]
    public void FactorType_IsTotp()
    {
        _provider.FactorType.ShouldBe(MfaFactorTypes.Totp);
    }

    [Theory]
    [InlineData(59L, 1L, "287082")]
    [InlineData(1111111109L, 37037036L, "081804")]
    [InlineData(1111111111L, 37037037L, "050471")]
    [InlineData(1234567890L, 41152263L, "005924")]
    [InlineData(2000000000L, 66666666L, "279037")]
    [InlineData(20000000000L, 666666666L, "353130")]
    public void ComputeCode_AndVerify_MatchRfc6238Sha1Vectors(long unixSeconds, long expectedStep, string expectedCode)
    {
        var computed = TotpFactorProvider.ComputeCode(Rfc6238SecretBytes, expectedStep);
        computed.ShouldBe(expectedCode);

        var utcNow = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        var result = _provider.Verify(Rfc6238SecretBase32, expectedCode, utcNow, lastAcceptedTimestep: null);

        result.IsValid.ShouldBeTrue();
        result.IsReplay.ShouldBeFalse();
        result.MatchedTimestep.ShouldBe(expectedStep);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void Verify_AcceptsSkewWithinPlusMinusOneStep(int stepOffset)
    {
        const long currentStep = 41152263L;
        var utcNow = DateTimeOffset.FromUnixTimeSeconds(currentStep * TotpFactorProvider.PeriodSeconds);
        var targetStep = currentStep + stepOffset;
        var code = TotpFactorProvider.ComputeCode(Rfc6238SecretBytes, targetStep);

        var result = _provider.Verify(Rfc6238SecretBase32, code, utcNow, lastAcceptedTimestep: null);

        result.IsValid.ShouldBeTrue();
        result.IsReplay.ShouldBeFalse();
        result.MatchedTimestep.ShouldBe(targetStep);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(2)]
    [InlineData(-5)]
    [InlineData(5)]
    public void Verify_RejectsCodesOutsidePlusMinusOneStepWindow(int stepOffset)
    {
        const long currentStep = 41152263L;
        var utcNow = DateTimeOffset.FromUnixTimeSeconds(currentStep * TotpFactorProvider.PeriodSeconds);
        var outOfWindowCode = TotpFactorProvider.ComputeCode(Rfc6238SecretBytes, currentStep + stepOffset);

        var result = _provider.Verify(Rfc6238SecretBase32, outOfWindowCode, utcNow, lastAcceptedTimestep: null);

        result.IsValid.ShouldBeFalse();
        result.IsReplay.ShouldBeFalse();
        result.MatchedTimestep.ShouldBeNull();
    }

    [Fact]
    public void Verify_RejectsReplayWhenMatchedStepLessThanOrEqualToLastAcceptedTimestep()
    {
        const long currentStep = 41152263L;
        var utcNow = DateTimeOffset.FromUnixTimeSeconds(currentStep * TotpFactorProvider.PeriodSeconds);
        var codeAtCurrent = TotpFactorProvider.ComputeCode(Rfc6238SecretBytes, currentStep);
        var codeAtPrevious = TotpFactorProvider.ComputeCode(Rfc6238SecretBytes, currentStep - 1);
        var codeAtNext = TotpFactorProvider.ComputeCode(Rfc6238SecretBytes, currentStep + 1);

        var sameStepReplay = _provider.Verify(Rfc6238SecretBase32, codeAtCurrent, utcNow, lastAcceptedTimestep: currentStep);
        sameStepReplay.IsValid.ShouldBeFalse();
        sameStepReplay.IsReplay.ShouldBeTrue();
        sameStepReplay.MatchedTimestep.ShouldBe(currentStep);

        var earlierStepReplay = _provider.Verify(Rfc6238SecretBase32, codeAtPrevious, utcNow, lastAcceptedTimestep: currentStep);
        earlierStepReplay.IsValid.ShouldBeFalse();
        earlierStepReplay.IsReplay.ShouldBeTrue();
        earlierStepReplay.MatchedTimestep.ShouldBe(currentStep - 1);

        var laterStepAccepted = _provider.Verify(Rfc6238SecretBase32, codeAtNext, utcNow, lastAcceptedTimestep: currentStep);
        laterStepAccepted.IsValid.ShouldBeTrue();
        laterStepAccepted.IsReplay.ShouldBeFalse();
        laterStepAccepted.MatchedTimestep.ShouldBe(currentStep + 1);
    }

    [Fact]
    public void Verify_PicksLatestMatchingTimestepWhenAdjacentStepsCollide()
    {
        // Verified RFC 6238 SHA-1 collision: steps 910737 and 910738 both produce "911617".
        const long stepA = 910737L;
        const long stepB = 910738L;
        const string collidingCode = "911617";

        TotpFactorProvider.ComputeCode(Rfc6238SecretBytes, stepA).ShouldBe(collidingCode);
        TotpFactorProvider.ComputeCode(Rfc6238SecretBytes, stepB).ShouldBe(collidingCode);

        var utcNow = DateTimeOffset.FromUnixTimeSeconds(stepA * TotpFactorProvider.PeriodSeconds);

        var result = _provider.Verify(Rfc6238SecretBase32, collidingCode, utcNow, lastAcceptedTimestep: stepA);

        result.IsValid.ShouldBeTrue();
        result.IsReplay.ShouldBeFalse();
        result.MatchedTimestep.ShouldBe(stepB);
    }

    [Theory]
    [InlineData(" 287 082 ")]
    [InlineData("287-082")]
    [InlineData("28-70-82")]
    public void Verify_AcceptsFormattedSixDigitCodesWithWhitespaceOrHyphens(string formattedCode)
    {
        var utcNow = DateTimeOffset.FromUnixTimeSeconds(59);

        var result = _provider.Verify(Rfc6238SecretBase32, formattedCode, utcNow, lastAcceptedTimestep: null);

        result.IsValid.ShouldBeTrue();
        result.MatchedTimestep.ShouldBe(1L);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("28708")]
    [InlineData("2870821")]
    [InlineData("28708a")]
    [InlineData("٢٨٧٠٨٢")]
    public void Verify_RejectsMalformedCodes(string malformedCode)
    {
        var utcNow = DateTimeOffset.FromUnixTimeSeconds(59);

        var result = _provider.Verify(Rfc6238SecretBase32, malformedCode, utcNow, lastAcceptedTimestep: null);

        result.IsValid.ShouldBeFalse();
        result.IsReplay.ShouldBeFalse();
        result.MatchedTimestep.ShouldBeNull();
    }

    [Fact]
    public void CreateEnrollment_Generates160BitUnpaddedBase32SecretAndValidOtpAuthUri()
    {
        var first = _provider.CreateEnrollment("Squid", "alice");
        var second = _provider.CreateEnrollment("Squid", "alice");

        first.RawSecret.Length.ShouldBe(32);
        first.RawSecret.ShouldNotContain("=");
        first.RawSecret.ShouldBe(first.RawSecret.ToUpperInvariant());
        first.ManualEntryKey.ShouldNotBeNullOrWhiteSpace();
        first.RawSecret.ShouldNotBe(second.RawSecret);

        TotpFactorProvider.TryBase32Decode(first.RawSecret, out var decodedBytes).ShouldBeTrue();
        decodedBytes.Length.ShouldBe(TotpFactorProvider.SecretByteLength);

        first.OtpAuthUri.ShouldBe(
            $"otpauth://totp/Squid:alice?secret={first.RawSecret}&issuer=Squid&algorithm=SHA1&digits=6&period=30");
    }

    [Fact]
    public void BuildEnrollmentFromSecret_EscapesIssuerAndAccountNameInOtpAuthUri()
    {
        var material = _provider.BuildEnrollmentFromSecret(
            Rfc6238SecretBase32.ToLowerInvariant(),
            "Acme & Co / Prod",
            "alice+ops@example.com");

        material.RawSecret.ShouldBe(Rfc6238SecretBase32);
        material.ManualEntryKey.ShouldBe(Rfc6238SecretBase32);
        material.OtpAuthUri.ShouldBe(
            $"otpauth://totp/Acme%20%26%20Co%20%2F%20Prod:alice%2Bops%40example.com?secret={Rfc6238SecretBase32}&issuer=Acme%20%26%20Co%20%2F%20Prod&algorithm=SHA1&digits=6&period=30");
    }
}
