using Squid.Core.Halibut;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Server;

namespace Squid.UnitTests.Halibut;

/// <summary>The pure rules of server-certificate rotation: what an agent must be told, and where each agent stands.</summary>
public sealed class ServerCertificateRotationPolicyTests
{
    private const string Old = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Next = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private const string Other = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";

    // ── NeedsAnnouncement: a server that never rotates sends nothing ─────────────────────────────────────

    [Theory]
    [InlineData(null, null, true, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", false)]                                                          // no rotation configured, agent trusts current: nothing to say
    [InlineData(null, null, true, "", false)]                                                                                                    // no rotation configured, agent reports nothing: still nothing (a rotation-free server never announces)
    [InlineData(null, null, true, "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", false)]                                                          // no rotation configured, agent trusts something else: still nothing
    [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", null, true, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true)]                       // next configured, agent lacks it
    [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", null, true, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA,BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", false)] // agent already has both
    [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", null, true, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa,bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", false)] // case-insensitive
    [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", null, false, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", false)]                      // old agent: cannot be told
    [InlineData(null, "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", true, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA,CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", true)] // retired certificate still trusted
    [InlineData(null, "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", true, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", false)]                      // retired already gone
    public void NeedsAnnouncement_Matrix(string next, string retired, bool advertises, string reported, bool expected)
    {
        var identity = Identity(Old, next, retired);

        ServerCertificateRotationPolicy.NeedsAnnouncement(identity, advertises, ServerCertificateRotationPolicy.SplitThumbprints(reported)).ShouldBe(expected);
    }

    [Fact]
    public void NeedsAnnouncement_NoIdentityConfigured_IsFalse()
    {
        ServerCertificateRotationPolicy.NeedsAnnouncement(Identity(string.Empty, Next, null), true, Array.Empty<string>()).ShouldBeFalse();
    }

    [Fact]
    public void BuildAnnouncement_CarriesCurrentNextAndRetired()
    {
        var announcement = ServerCertificateRotationPolicy.BuildAnnouncement(Identity(Old, Next, Other));

        announcement.Current.ShouldBe(Old);
        announcement.Next.ShouldBe(new[] { Next });
        announcement.Retired.ShouldBe(new[] { Other });
    }

    // ── Classify: what the operator sees ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Classify_NeverProbed()
    {
        ServerCertificateRotationPolicy.Classify(Identity(Old, Next, null), null).ShouldBe(ServerCertificateRotationState.NotProbed);
        ServerCertificateRotationPolicy.Classify(Identity(Old, Next, null), MachineRuntimeCapabilities.Empty).ShouldBe(ServerCertificateRotationState.NotProbed);
    }

    [Fact]
    public void Classify_AgentThatPredatesRotation_IsUnsupported()
    {
        ServerCertificateRotationPolicy.Classify(Identity(Old, Next, null), Probed(services: new[] { "IScriptService/v1" }, trust: string.Empty)).ShouldBe(ServerCertificateRotationState.Unsupported);
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", ServerCertificateRotationState.Pending)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA,BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", ServerCertificateRotationState.Confirmed)]
    [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB", ServerCertificateRotationState.Pending)]
    public void Classify_DuringRotation_ConfirmedOnlyWhenTheAgentTrustsBoth(string trust, ServerCertificateRotationState expected)
    {
        ServerCertificateRotationPolicy.Classify(Identity(Old, Next, null), Probed(trust: trust)).ShouldBe(expected);
    }

    [Fact]
    public void Classify_AfterPromotion_AgentStillTrustingTheRetiredCertificateIsPending()
    {
        var identity = Identity(Next, null, Old);

        ServerCertificateRotationPolicy.Classify(identity, Probed(trust: $"{Old},{Next}")).ShouldBe(ServerCertificateRotationState.Pending);
        ServerCertificateRotationPolicy.Classify(identity, Probed(trust: Next)).ShouldBe(ServerCertificateRotationState.Confirmed);
    }

    // ── Report parsing ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ReportedTrust_AndAdvertisesService_ReadTheAgentsCapabilities()
    {
        var response = new CapabilitiesResponse { SupportedServices = new List<string> { ServerCertificateCapabilities.V1 }, Metadata = new Dictionary<string, string> { [ServerCertificateCapabilities.TrustMetadataKey] = "aa, bb" } };

        ServerCertificateRotationPolicy.AdvertisesService(response).ShouldBeTrue();
        ServerCertificateRotationPolicy.ReportedTrust(response).ShouldBe(new[] { "AA", "BB" });
        ServerCertificateRotationPolicy.AdvertisesService(new CapabilitiesResponse()).ShouldBeFalse();
        ServerCertificateRotationPolicy.ReportedTrust(new CapabilitiesResponse()).ShouldBeEmpty();
    }

    // ── Memo ─────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Memo_SendsOncePerState_AndAgainWhenItChanges_OrAfterTheRetryWindow_OrAfterAFailure()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var memo = new ServerCertificateAnnouncementMemo(clock);
        var announcement = ServerCertificateRotationPolicy.BuildAnnouncement(Identity(Old, Next, null));

        memo.ShouldSend(1, announcement, new[] { Old }).ShouldBeTrue();
        memo.ShouldSend(1, announcement, new[] { Old }).ShouldBeFalse("the agent's report has not caught up yet");
        memo.ShouldSend(2, announcement, new[] { Old }).ShouldBeTrue("memory is per machine");
        memo.ShouldSend(1, announcement, new[] { Old, Other }).ShouldBeTrue("the agent's report changed");

        clock.Advance(ServerCertificateAnnouncementMemo.RetryAfter + TimeSpan.FromSeconds(1));
        memo.ShouldSend(1, announcement, new[] { Old, Other }).ShouldBeTrue("a send the agent never acted on is retried");

        memo.Forget(1);
        memo.ShouldSend(1, announcement, new[] { Old, Other }).ShouldBeTrue("a failed send is forgotten");
    }

    private static IServerCertificateIdentity Identity(string current, string next, string retired)
    {
        var mock = new Mock<IServerCertificateIdentity>();

        mock.SetupGet(i => i.Current).Returns(current);
        mock.SetupGet(i => i.Next).Returns(next);
        mock.SetupGet(i => i.Retired).Returns(string.IsNullOrEmpty(retired) ? Array.Empty<string>() : new[] { retired });

        return mock.Object;
    }

    private static MachineRuntimeCapabilities Probed(string trust, string[] services = null) => new()
    {
        ServerTrust = trust,
        SupportedServices = services ?? new[] { "IScriptService/v1", ServerCertificateCapabilities.V1 },
        ObservedAt = DateTimeOffset.UtcNow
    };
}
