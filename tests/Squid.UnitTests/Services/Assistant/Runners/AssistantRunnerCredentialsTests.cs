using System.Linq;
using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Models.Assistant.Runners;

namespace Squid.UnitTests.Services.Assistant.Runners;

public class AssistantRunnerCredentialsTests
{
    [Fact]
    public void TheWireConstants_ArePinned_TheRunnerAndTheServerBuildAgainstThem()
    {
        AssistantRunnerProtocol.RunnerTokenHeader.ShouldBe("X-Squid-Runner-Token");
        AssistantRunnerProtocol.RunTokenHeader.ShouldBe("X-Squid-Run-Token");
        AssistantRunnerProtocol.RelaysProgressHeader.ShouldBe("X-Squid-Relays-Progress");
        AssistantRunnerProtocol.RunnerTokenPrefix.ShouldBe("sqr_");
        AssistantRunnerProtocol.RunTokenPrefix.ShouldBe("sqt_");
        AssistantRunnerProtocol.Version.ShouldBe(1);
        AssistantRunnerProtocol.MinVersion.ShouldBe(1);
        (AssistantRunnerProtocol.InputMessage, AssistantRunnerProtocol.InputApproval).ShouldBe(("message", "approval"));
        (AssistantRunnerProtocol.OutcomeCompleted, AssistantRunnerProtocol.OutcomeCancelled, AssistantRunnerProtocol.OutcomeFailed).ShouldBe(("completed", "cancelled", "failed"));
        (AssistantRunnerProtocol.StateRunning, AssistantRunnerProtocol.StateCancelling, AssistantRunnerProtocol.StateLost).ShouldBe(("Running", "Cancelling", "Lost"));
    }

    [Fact]
    public void TheLimits_AreTheOnesTheContractSays()
    {
        AssistantRunnerLimits.PairingLifetime.ShouldBe(TimeSpan.FromMinutes(10));
        AssistantRunnerLimits.OnlineWindow.ShouldBe(TimeSpan.FromSeconds(60));
        AssistantRunnerLimits.OfflineRunTimeout.ShouldBe(TimeSpan.FromMinutes(2));
        AssistantRunnerLimits.LeaseSeconds.ShouldBe(30);
        AssistantRunnerLimits.MaxWaitSeconds.ShouldBe(25);
        AssistantRunnerLimits.MaxTextBytesPerCall.ShouldBe(64 * 1024);
        AssistantRunnerLimits.MaxTextBytesPerRun.ShouldBe(2 * 1024 * 1024);
        AssistantRunnerLimits.MaxHistoryBytes.ShouldBe(200 * 1024);
        AssistantRunnerLimits.MaxRunnersPerUser.ShouldBe(20);
    }

    [Fact]
    public void ATokenIsPrefixed_Random_AndNeverRepeats()
    {
        var runnerTokens = Enumerable.Range(0, 50).Select(_ => AssistantRunnerCredentials.NewRunnerToken()).ToList();
        var runTokens = Enumerable.Range(0, 50).Select(_ => AssistantRunnerCredentials.NewRunToken()).ToList();

        runnerTokens.ShouldAllBe(t => t.StartsWith("sqr_") && t.Length > 40);
        runTokens.ShouldAllBe(t => t.StartsWith("sqt_") && t.Length > 40);
        runnerTokens.Distinct().Count().ShouldBe(50);
        runTokens.Distinct().Count().ShouldBe(50);
    }

    [Fact]
    public void ARunnerToken_IsNotARunToken_AndTheOtherWayRound()
    {
        AssistantRunnerCredentials.LooksLikeRunnerToken(AssistantRunnerCredentials.NewRunToken()).ShouldBeFalse();
        AssistantRunnerCredentials.LooksLikeRunToken(AssistantRunnerCredentials.NewRunnerToken()).ShouldBeFalse();
        AssistantRunnerCredentials.LooksLikeRunnerToken(AssistantRunnerCredentials.NewRunnerToken()).ShouldBeTrue();
        AssistantRunnerCredentials.LooksLikeRunToken(AssistantRunnerCredentials.NewRunToken()).ShouldBeTrue();
        AssistantRunnerCredentials.LooksLikeRunnerToken(null).ShouldBeFalse();
        AssistantRunnerCredentials.LooksLikeRunToken("sqt_" + new string('a', 200)).ShouldBeFalse("a value that long is no token and is never hashed");
    }

    [Fact]
    public void ACode_IsEightCharactersOfAReadableAlphabet_InTwoGroups()
    {
        var codes = Enumerable.Range(0, 400).Select(_ => AssistantRunnerCredentials.NewPairingCode()).ToList();

        codes.ShouldAllBe(c => c.Length == 9 && c[4] == '-');
        string.Concat(codes).Replace("-", string.Empty).ShouldAllBe(c => AssistantRunnerLimits.PairingAlphabet.Contains(c));
        string.Concat(codes).ShouldNotContain("0");
        string.Concat(codes).ShouldNotContain("O");
        string.Concat(codes).ShouldNotContain("1");
        string.Concat(codes).ShouldNotContain("I");
        string.Concat(codes).ShouldNotContain("L");
        codes.Distinct().Count().ShouldBeGreaterThan(395);
    }

    [Theory]
    [InlineData("abcd-efgh", "ABCDEFGH")]
    [InlineData(" ABCD EFGH ", "ABCDEFGH")]
    [InlineData("ABCDEFGH", "ABCDEFGH")]
    [InlineData("ABCD-EFG", null)]
    [InlineData("ABCD-EFGHJ", null)]
    [InlineData("ABCD-EFG0", null)]
    [InlineData("ABCD-EFGO", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ACodeAsTyped_IsNormalised_ThingsThatCannotBeACodeAreNone(string typed, string expected)
    {
        AssistantRunnerCredentials.NormalizeCode(typed).ShouldBe(expected);
    }

    [Fact]
    public void AHash_IsHexSha256_Stable_AndOfTheWholeCredential()
    {
        AssistantRunnerCredentials.Hash("sqr_a").ShouldBe(AssistantRunnerCredentials.Hash("sqr_a"));
        AssistantRunnerCredentials.Hash("sqr_a").ShouldNotBe(AssistantRunnerCredentials.Hash("sqr_b"));
        AssistantRunnerCredentials.Hash("sqr_a").Length.ShouldBe(64);
        AssistantRunnerCredentials.Hash("sqr_a").ShouldNotContain("sqr_a");
        AssistantRunnerCredentials.Hash("abc").ShouldBe("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    }

    [Fact]
    public void AHashMatches_OnlyItsOwnCredential()
    {
        var token = AssistantRunnerCredentials.NewRunnerToken();
        var stored = AssistantRunnerCredentials.Hash(token);

        AssistantRunnerCredentials.HashMatches(stored, token).ShouldBeTrue();
        AssistantRunnerCredentials.HashMatches(stored, token + "x").ShouldBeFalse();
        AssistantRunnerCredentials.HashMatches(null, token).ShouldBeFalse();
        AssistantRunnerCredentials.HashesEqual(stored, stored).ShouldBeTrue();
        AssistantRunnerCredentials.HashesEqual(stored, AssistantRunnerCredentials.Hash("other")).ShouldBeFalse();
        AssistantRunnerCredentials.HashesEqual(stored, null).ShouldBeFalse();
    }
}
