using System.Linq;
using System.Collections.Generic;
using Renci.SshNet;
using Squid.Core.Services.DeploymentExecution.Ssh;

namespace Squid.UnitTests.Services.Deployments.Ssh;

public class SshHostKeyTrustTests
{
    private const string Presented = "W3TpoQ1koYZ8scRhKMuSJw7IHX48c4j0i6LryQ6nShU";
    private const string Other = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    // ── decision table ────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, Presented, SshHostKeyVerdict.LearnFirstUse)]
    [InlineData("", Presented, SshHostKeyVerdict.LearnFirstUse)]
    [InlineData(Presented, Presented, SshHostKeyVerdict.Trusted)]
    [InlineData("SHA256:" + Presented, Presented, SshHostKeyVerdict.Trusted)]
    [InlineData("sha256:" + Presented, "SHA256:" + Presented, SshHostKeyVerdict.Trusted)]
    [InlineData("  SHA256:" + Presented + "  ", Presented, SshHostKeyVerdict.Trusted)]
    [InlineData(Other, Presented, SshHostKeyVerdict.Mismatch)]
    [InlineData("SHA256:" + Other, "SHA256:" + Presented, SshHostKeyVerdict.Mismatch)]
    [InlineData("   ", Presented, SshHostKeyVerdict.Mismatch)]                 // a whitespace-only pin is a configured pin that matches nothing, exactly as before
    [InlineData("aa:bb:cc:dd", Presented, SshHostKeyVerdict.Mismatch)]          // an MD5-style pin never matched a SHA-256 presentation and still does not
    [InlineData(null, "", SshHostKeyVerdict.Mismatch)]                          // nothing presented: nothing to learn
    [InlineData(null, null, SshHostKeyVerdict.Mismatch)]
    public void Decide_FollowsTheTable(string expected, string presented, SshHostKeyVerdict verdict)
    {
        SshHostKeyPolicy.Decide(expected, presented).ShouldBe(verdict);
    }

    [Fact]
    public void RecordedForm_IsWhatSshKeygenPrints_WhetherOrNotThePresentedValueCarriesThePrefix()
    {
        SshHostKeyPolicy.ToRecordedForm(Presented).ShouldBe("SHA256:" + Presented);
        SshHostKeyPolicy.ToRecordedForm("SHA256:" + Presented).ShouldBe("SHA256:" + Presented);
    }

    [Fact]
    public void ARecordedFingerprint_IsTrustedWhenThatSameKeyIsPresentedAgain()
    {
        SshHostKeyPolicy.Decide(SshHostKeyPolicy.ToRecordedForm(Presented), Presented).ShouldBe(SshHostKeyVerdict.Trusted);
    }

    // ── the scope applying the table ──────────────────────────────────────

    [Fact]
    public void Configured_MatchingKey_IsTrusted_AndTheStoreIsNeverTouched()
    {
        var store = new RecordingStore(new SshHostKeyLearnResult(null, false));
        var scope = NewScope("SHA256:" + Presented, store, machineId: 7);

        scope.IsHostKeyTrusted(Presented).ShouldBeTrue();

        store.Calls.ShouldBeEmpty();
        scope.HostKeyNotice.ShouldBeNull();
    }

    [Fact]
    public void Configured_DifferentKey_IsRefused_AndTheStoreIsNeverTouched()
    {
        var store = new RecordingStore(new SshHostKeyLearnResult(null, false));
        var scope = NewScope("SHA256:" + Other, store, machineId: 7);

        scope.IsHostKeyTrusted(Presented).ShouldBeFalse();

        store.Calls.ShouldBeEmpty("a pin the operator configured is never replaced by a learned one");
    }

    [Fact]
    public void NoPin_ASavedTarget_LearnsThePresentedKey_AndRemembersItForTheNextConnectionOfTheScope()
    {
        var store = new RecordingStore(new SshHostKeyLearnResult("SHA256:" + Presented, true));
        var scope = NewScope(string.Empty, store, machineId: 7);

        scope.IsHostKeyTrusted(Presented).ShouldBeTrue();
        scope.IsHostKeyTrusted(Presented).ShouldBeTrue("the SFTP connection of the same scope");

        store.Calls.Select(c => $"{c.MachineId}|{c.Fingerprint}").ShouldBe(new[] { "7|SHA256:" + Presented }, "the second connection compares against what was learned instead of asking again");
        scope.HostKeyNotice.ShouldContain("SHA256:" + Presented);
        scope.HostKeyNotice.ShouldContain("first use");
    }

    [Fact]
    public void NoPin_TheLearnedKeyDiffers_ItWarnsWithBothKeysAndHowToFixIt_AndTheConnectionContinues()
    {
        var store = new RecordingStore(new SshHostKeyLearnResult("SHA256:" + Other, false));
        var scope = NewScope(null, store, machineId: 7);

        scope.IsHostKeyTrusted(Presented).ShouldBeTrue("a rebuilt host or a load-balanced pool must keep deploying");

        scope.HostKeyNotice.ShouldContain("SHA256:" + Other);
        scope.HostKeyNotice.ShouldContain("SHA256:" + Presented);
        scope.HostKeyNotice.ShouldContain("clear the target's fingerprint to re-learn");
        scope.HostKeyNotice.ShouldContain("set the fingerprint on the target");
    }

    [Fact]
    public void NoPin_TheLearnedKeyDiffers_TheSecondConnectionOfTheScopeAlsoContinues_WithoutAskingTheStoreAgain()
    {
        var store = new RecordingStore(new SshHostKeyLearnResult("SHA256:" + Other, false));
        var scope = NewScope(null, store, machineId: 7);

        scope.IsHostKeyTrusted(Presented).ShouldBeTrue();
        scope.IsHostKeyTrusted(Presented).ShouldBeTrue();

        store.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public void NoPin_TheOperatorSetOneMeanwhile_ItIsStrict_AndAMismatchIsRefused()
    {
        var store = new RecordingStore(new SshHostKeyLearnResult("SHA256:" + Other, false, Configured: true));

        NewScope(null, store, machineId: 7).IsHostKeyTrusted(Presented).ShouldBeFalse();
        NewScope(null, new RecordingStore(new SshHostKeyLearnResult("SHA256:" + Presented, false, Configured: true)), machineId: 7).IsHostKeyTrusted(Presented).ShouldBeTrue();
    }

    [Fact]
    public void NoPin_AnotherConnectionRecordedTheSameKeyFirst_IsTrusted_WithoutClaimingToHaveLearnedIt()
    {
        var store = new RecordingStore(new SshHostKeyLearnResult("SHA256:" + Presented, false));
        var scope = NewScope(null, store, machineId: 7);

        scope.IsHostKeyTrusted(Presented).ShouldBeTrue();

        scope.HostKeyNotice.ShouldBeNull("only the connection that wrote it reports it");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NoPin_NotASavedTarget_IsAcceptedUnverified_AsBefore_AndNothingIsRecorded(int machineId)
    {
        var store = new RecordingStore(new SshHostKeyLearnResult("SHA256:x", true));
        var scope = NewScope(null, store, machineId);

        scope.IsHostKeyTrusted(Presented).ShouldBeTrue();

        store.Calls.ShouldBeEmpty();
        scope.HostKeyNotice.ShouldBeNull();
    }

    [Fact]
    public void NoPin_NoStoreAvailable_IsAcceptedUnverified_AsBefore()
    {
        NewScope(null, store: null, machineId: 7).IsHostKeyTrusted(Presented).ShouldBeTrue();
    }

    [Fact]
    public void NoPin_TheStoreFails_TheConnectionIsAcceptedAsBefore_NotFailedForABookkeepingError()
    {
        var scope = NewScope(null, new RecordingStore(new InvalidOperationException("db down")), machineId: 7);

        scope.IsHostKeyTrusted(Presented).ShouldBeTrue();

        scope.HostKeyNotice.ShouldBeNull();
    }

    [Fact]
    public void NoPin_TheMachineIsGone_IsAcceptedAsBefore()
    {
        NewScope(null, new RecordingStore(new SshHostKeyLearnResult(null, false)), machineId: 7).IsHostKeyTrusted(Presented).ShouldBeTrue();
    }

    [Fact]
    public void TheMismatchMessage_NamesBothKeys_AndHowToAcceptALegitimateRotation()
    {
        var message = new SshHostKeyMismatchException("h.example", 2222, "SHA256:expected", "SHA256:presented").Message;

        message.ShouldContain("h.example:2222");
        message.ShouldContain("SHA256:expected");
        message.ShouldContain("SHA256:presented");
        message.ShouldContain("edit the target");
        message.ShouldContain("clear it");
        SshTransientErrorDetector.IsTransient(new SshHostKeyMismatchException("h", 22, "a", "b")).ShouldBeFalse("a changed host key is never retried");
    }

    [Fact]
    public void ADeployThatLearnedAKey_SaysSoInItsLog_OneThatDidNot_IsUntouched()
    {
        var learned = new Mock<ISshConnectionScope>();
        learned.SetupGet(s => s.HostKeyNotice).Returns("noticed SHA256:abc");
        var plain = new Mock<ISshConnectionScope>();

        var withNotice = SshExecutionStrategy.WithHostKeyNotice(new Squid.Core.Services.DeploymentExecution.Script.ScriptExecutionResult { Success = true, LogLines = new List<string> { "out" } }, learned.Object);
        var without = SshExecutionStrategy.WithHostKeyNotice(new Squid.Core.Services.DeploymentExecution.Script.ScriptExecutionResult { Success = true, LogLines = new List<string> { "out" } }, plain.Object);

        withNotice.LogLines.Count.ShouldBe(2);
        withNotice.LogLines[0].ShouldContain("SHA256:abc");
        
        withNotice.LogLines[1].ShouldBe("out");
        without.LogLines.ShouldBe(new[] { "out" });
    }

    [Fact]
    public void AHealthCheckThatLearnedAKey_SaysSoInItsResult_OneThatDidNot_AddsNothing()
    {
        var learned = new Mock<ISshConnectionScope>();
        learned.SetupGet(s => s.HostKeyNotice).Returns("noticed SHA256:abc");

        SshHealthCheckStrategy.HostKeyNote(learned.Object).ShouldContain("SHA256:abc");
        SshHealthCheckStrategy.HostKeyNote(new Mock<ISshConnectionScope>().Object).ShouldBeEmpty();
    }

    private static SshConnectionScope NewScope(string configured, ISshHostKeyStore store, int machineId)
    {
        var connectionInfo = new ConnectionInfo("h.example", 22, "u", new PasswordAuthenticationMethod("u", "p"));

        return new SshConnectionScope(connectionInfo, configured, store, machineId);
    }

    private sealed class RecordingStore : ISshHostKeyStore
    {
        private readonly SshHostKeyLearnResult _result;
        private readonly Exception _failure;

        public List<(int MachineId, string Fingerprint)> Calls { get; } = new();

        public RecordingStore(SshHostKeyLearnResult result) => _result = result;

        public RecordingStore(Exception failure) => _failure = failure;

        public Task<SshHostKeyLearnResult> LearnAsync(int machineId, string presentedFingerprint, CancellationToken ct)
        {
            Calls.Add((machineId, presentedFingerprint));

            return _failure != null ? Task.FromException<SshHostKeyLearnResult>(_failure) : Task.FromResult(_result);
        }
    }
}
