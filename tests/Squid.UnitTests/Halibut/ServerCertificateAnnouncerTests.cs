using Halibut;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Contracts.Tentacle;

namespace Squid.UnitTests.Halibut;

/// <summary>
/// The announcer's decisions with a spy in place of the wire, plus the SEAM tests: both agent health-check strategies must call it.
/// A guard that is correct but never called protects nothing, so deleting either call site must turn a test here red.
/// </summary>
public sealed class ServerCertificateAnnouncerTests
{
    private const string Old = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Next = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    private readonly Mock<IServerCertificateClientFactory> _clients = new();
    private readonly Mock<IAsyncServerCertificateService> _client = new();
    private readonly ServerCertificateAnnouncementMemo _memo = new();
    private readonly ServiceEndPoint _endpoint = new(new Uri("poll://sub/"), Old, global::Halibut.Diagnostics.HalibutTimeoutsAndLimits.RecommendedValues());

    public ServerCertificateAnnouncerTests()
    {
        _clients.Setup(c => c.CreateServerCertificateClient(It.IsAny<ServiceEndPoint>())).Returns(_client.Object);
        _client.Setup(c => c.AnnounceAsync(It.IsAny<ServerCertificateAnnouncement>())).ReturnsAsync(new ServerCertificateAnnouncementResponse { TrustedThumbprints = { Old, Next } });
    }

    [Fact]
    public async Task AgentThatCanBeToldAndLacksTheNextCertificate_IsAnnouncedTo()
    {
        await Announcer(Identity(Old, Next)).AnnounceIfNeededAsync(7, _endpoint, Caps(trust: Old), CancellationToken.None);

        _client.Verify(c => c.AnnounceAsync(It.Is<ServerCertificateAnnouncement>(a => a.Current == Old && a.Next.Count == 1 && a.Next[0] == Next)), Times.Once);
    }

    [Fact]
    public async Task AgentThatAlreadyTrustsBoth_IsNotAnnouncedTo()
    {
        await Announcer(Identity(Old, Next)).AnnounceIfNeededAsync(7, _endpoint, Caps(trust: $"{Old},{Next}"), CancellationToken.None);

        _clients.Verify(c => c.CreateServerCertificateClient(It.IsAny<ServiceEndPoint>()), Times.Never);
    }

    [Fact]
    public async Task OldAgent_WithoutTheService_IsNeverCalled()
    {
        await Announcer(Identity(Old, Next)).AnnounceIfNeededAsync(7, _endpoint, new CapabilitiesResponse { SupportedServices = { "IScriptService/v1" } }, CancellationToken.None);

        _clients.Verify(c => c.CreateServerCertificateClient(It.IsAny<ServiceEndPoint>()), Times.Never, "calling a service an old agent never registered would just be a transport error");
    }

    [Fact]
    public async Task NoRotationConfigured_NeverCallsAnyAgent()
    {
        await Announcer(Identity(Old, null)).AnnounceIfNeededAsync(7, _endpoint, Caps(trust: string.Empty), CancellationToken.None);

        _clients.Verify(c => c.CreateServerCertificateClient(It.IsAny<ServiceEndPoint>()), Times.Never);
    }

    [Fact]
    public async Task AnAgentThatFails_DoesNotThrow_AndIsRetriedOnTheNextCheck()
    {
        _client.SetupSequence(c => c.AnnounceAsync(It.IsAny<ServerCertificateAnnouncement>())).ThrowsAsync(new System.IO.IOException("boom")).ReturnsAsync(new ServerCertificateAnnouncementResponse());
        var announcer = Announcer(Identity(Old, Next));

        await Should.NotThrowAsync(() => announcer.AnnounceIfNeededAsync(7, _endpoint, Caps(trust: Old), CancellationToken.None));
        await announcer.AnnounceIfNeededAsync(7, _endpoint, Caps(trust: Old), CancellationToken.None);

        _client.Verify(c => c.AnnounceAsync(It.IsAny<ServerCertificateAnnouncement>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ARepeatedCheck_BeforeTheAgentsReportCatchesUp_DoesNotAnnounceAgain()
    {
        var announcer = Announcer(Identity(Old, Next));

        await announcer.AnnounceIfNeededAsync(7, _endpoint, Caps(trust: Old), CancellationToken.None);
        await announcer.AnnounceIfNeededAsync(7, _endpoint, Caps(trust: Old), CancellationToken.None);

        _client.Verify(c => c.AnnounceAsync(It.IsAny<ServerCertificateAnnouncement>()), Times.Once);
    }

    // ── Seams: the health-check strategies really call the announcer ─────────────────────────────────────

    [Fact]
    public async Task TentacleHealthCheck_CallsTheAnnouncer_WithTheProbeResponseAndTheMachine()
    {
        var announcer = new Mock<IServerCertificateAnnouncer>();
        var factory = FactoryReturning(Caps(trust: Old));
        var strategy = new TentacleHealthCheckStrategy(factory, certificateAnnouncer: announcer.Object);

        var result = await strategy.CheckHealthAsync(Machine("TentaclePolling"), null, CancellationToken.None);

        result.Healthy.ShouldBeTrue();
        announcer.Verify(a => a.AnnounceIfNeededAsync(11, It.IsAny<ServiceEndPoint>(), It.Is<CapabilitiesResponse>(r => r.AgentVersion == "2.0.0"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task KubernetesAgentHealthCheck_CallsTheAnnouncer_WithTheProbeResponseAndTheMachine()
    {
        var announcer = new Mock<IServerCertificateAnnouncer>();
        var factory = FactoryReturning(Caps(trust: Old));
        var strategy = new KubernetesAgentHealthCheckStrategy(factory, certificateAnnouncer: announcer.Object);

        var result = await strategy.CheckHealthAsync(Machine("KubernetesAgent"), null, CancellationToken.None);

        result.Healthy.ShouldBeTrue();
        announcer.Verify(a => a.AnnounceIfNeededAsync(11, It.IsAny<ServiceEndPoint>(), It.Is<CapabilitiesResponse>(r => r.AgentVersion == "2.0.0"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnAgentThatRefusesTheAnnouncement_NeverFailsTheHealthCheck_OfEitherStrategy()
    {
        _client.Setup(c => c.AnnounceAsync(It.IsAny<ServerCertificateAnnouncement>())).ThrowsAsync(new System.IO.IOException("refused"));
        var announcer = Announcer(Identity(Old, Next));
        var factory = FactoryReturning(Caps(trust: Old));

        (await new TentacleHealthCheckStrategy(factory, certificateAnnouncer: announcer).CheckHealthAsync(Machine("TentaclePolling"), null, CancellationToken.None)).Healthy.ShouldBeTrue();
        _memo.Forget(11);
        (await new KubernetesAgentHealthCheckStrategy(factory, certificateAnnouncer: announcer).CheckHealthAsync(Machine("KubernetesAgent"), null, CancellationToken.None)).Healthy.ShouldBeTrue();
    }

    private ServerCertificateAnnouncer Announcer(IServerCertificateIdentity identity) => new(identity, _clients.Object, _memo);

    private static IHalibutClientFactory FactoryReturning(CapabilitiesResponse response)
    {
        var caps = new Mock<IAsyncCapabilitiesService>();
        var factory = new Mock<IHalibutClientFactory>();

        caps.Setup(c => c.GetCapabilitiesAsync(It.IsAny<CapabilitiesRequest>())).ReturnsAsync(response);
        factory.Setup(f => f.CreateCapabilitiesClient(It.IsAny<ServiceEndPoint>())).Returns(caps.Object);

        return factory.Object;
    }

    private static Machine Machine(string style) => new() { Id = 11, Name = "m", Endpoint = $"{{\"CommunicationStyle\":\"{style}\",\"SubscriptionId\":\"sub-11\",\"Thumbprint\":\"AABB\"}}" };

    private static CapabilitiesResponse Caps(string trust) => new()
    {
        AgentVersion = "2.0.0",
        SupportedServices = new List<string> { "IScriptService/v1", ServerCertificateCapabilities.V1 },
        Metadata = new Dictionary<string, string> { [ServerCertificateCapabilities.TrustMetadataKey] = trust }
    };

    private static IServerCertificateIdentity Identity(string current, string next)
    {
        var mock = new Mock<IServerCertificateIdentity>();

        mock.SetupGet(i => i.Current).Returns(current);
        mock.SetupGet(i => i.Next).Returns(next);
        mock.SetupGet(i => i.Retired).Returns(Array.Empty<string>());

        return mock.Object;
    }
}
