using System.Linq;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Server;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Server;

namespace Squid.UnitTests.Services.Server;

/// <summary>What the operator sees during a rotation: per-agent state from what each agent last reported, and whether promoting is safe.</summary>
public sealed class ServerCertificateRotationServiceTests
{
    private const string Old = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Next = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    private readonly Mock<IMachineDataProvider> _machines = new();
    private readonly Mock<IMachineRuntimeCapabilitiesPersistence> _capabilities = new();
    private readonly List<(int, MachineRuntimeCapabilities)> _reported = new();
    private readonly List<Machine> _fleet = new();

    public ServerCertificateRotationServiceTests()
    {
        _machines.Setup(m => m.GetMachinesAllSpacesLeastRecentlyCheckedFirstAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _fleet);
        _capabilities.Setup(c => c.LoadAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _reported);
    }

    [Fact]
    public async Task EveryAgentConfirmed_ReadyToPromote()
    {
        AddAgent(1, "TentaclePolling", Trusting(Old, Next));
        AddAgent(2, "KubernetesAgent", Trusting(Old, Next));

        var status = await Service(Old, Next).GetStatusAsync(CancellationToken.None);

        status.ReadyToPromote.ShouldBeTrue();
        status.ConfirmedCount.ShouldBe(2);
        status.CurrentThumbprint.ShouldBe(Old);
        status.NextThumbprint.ShouldBe(Next);
    }

    [Fact]
    public async Task APendingAgent_BlocksPromotion()
    {
        AddAgent(1, "TentaclePolling", Trusting(Old, Next));
        AddAgent(2, "TentacleListening", Trusting(Old));

        var status = await Service(Old, Next).GetStatusAsync(CancellationToken.None);

        status.ReadyToPromote.ShouldBeFalse();
        status.PendingCount.ShouldBe(1);
        status.Machines.Single(m => m.MachineId == 2).State.ShouldBe(ServerCertificateRotationState.Pending);
    }

    [Fact]
    public async Task AnAgentThatPredatesRotation_BlocksPromotion_AndIsCountedUnsupported()
    {
        AddAgent(1, "TentaclePolling", Trusting(Old, Next));
        AddAgent(2, "TentaclePolling", Capabilities(string.Empty, "IScriptService/v1"));

        var status = await Service(Old, Next).GetStatusAsync(CancellationToken.None);

        status.ReadyToPromote.ShouldBeFalse("promoting would strand the old agent");
        status.UnsupportedCount.ShouldBe(1);
    }

    [Fact]
    public async Task AnAgentNeverProbed_BlocksPromotion()
    {
        AddAgent(1, "TentaclePolling", capabilities: null);

        var status = await Service(Old, Next).GetStatusAsync(CancellationToken.None);

        status.ReadyToPromote.ShouldBeFalse();
        status.NotProbedCount.ShouldBe(1);
    }

    [Fact]
    public async Task ADisabledUnconfirmedAgent_IsListed_ButDoesNotBlock()
    {
        AddAgent(1, "TentaclePolling", Trusting(Old, Next));
        AddAgent(2, "TentaclePolling", Trusting(Old), disabled: true);

        var status = await Service(Old, Next).GetStatusAsync(CancellationToken.None);

        status.ReadyToPromote.ShouldBeTrue();
        status.Machines.Single(m => m.MachineId == 2).IsDisabled.ShouldBeTrue();
        status.Machines.Single(m => m.MachineId == 2).State.ShouldBe(ServerCertificateRotationState.Pending);
    }

    [Fact]
    public async Task TargetsThatDoNotUseHalibut_AreNotListed()
    {
        AddAgent(1, "KubernetesApi", capabilities: null);
        AddAgent(2, "Ssh", capabilities: null);
        AddAgent(3, "TentaclePolling", Trusting(Old, Next));

        var status = await Service(Old, Next).GetStatusAsync(CancellationToken.None);

        status.Machines.Select(m => m.MachineId).ShouldBe(new[] { 3 });
    }

    [Fact]
    public async Task NoRotationConfigured_IsNeverReadyToPromote_AndSaysSo()
    {
        AddAgent(1, "TentaclePolling", Trusting(Old));

        var status = await Service(Old, null).GetStatusAsync(CancellationToken.None);

        status.NextThumbprint.ShouldBeNull();
        status.ReadyToPromote.ShouldBeFalse();
    }

    [Fact]
    public async Task AfterPromotion_AgentsStillTrustingTheRetiredCertificate_ArePending()
    {
        AddAgent(1, "TentaclePolling", Trusting(Next));
        AddAgent(2, "TentaclePolling", Trusting(Old, Next));

        var status = await Service(Next, null, retired: Old).GetStatusAsync(CancellationToken.None);

        status.RetiredThumbprints.ShouldBe(new[] { Old });
        status.Machines.Single(m => m.MachineId == 1).State.ShouldBe(ServerCertificateRotationState.Confirmed);
        status.Machines.Single(m => m.MachineId == 2).State.ShouldBe(ServerCertificateRotationState.Pending);
    }

    private void AddAgent(int id, string style, MachineRuntimeCapabilities capabilities, bool disabled = false)
    {
        _fleet.Add(new Machine { Id = id, Name = $"agent-{id}", IsDisabled = disabled, Endpoint = $"{{\"CommunicationStyle\":\"{style}\"}}" });

        if (capabilities != null) _reported.Add((id, capabilities));
    }

    private static MachineRuntimeCapabilities Trusting(params string[] thumbprints) => Capabilities(string.Join(",", thumbprints), "IScriptService/v1", ServerCertificateCapabilities.V1);

    private static MachineRuntimeCapabilities Capabilities(string trust, params string[] services) => new() { ServerTrust = trust, SupportedServices = services, AgentVersion = "2.0.0", ObservedAt = DateTimeOffset.UtcNow };

    private ServerCertificateRotationService Service(string current, string next, string retired = null)
    {
        var identity = new Mock<IServerCertificateIdentity>();

        identity.SetupGet(i => i.Current).Returns(current);
        identity.SetupGet(i => i.Next).Returns(next);
        identity.SetupGet(i => i.Retired).Returns(retired == null ? Array.Empty<string>() : new[] { retired });

        return new ServerCertificateRotationService(identity.Object, _machines.Object, _capabilities.Object);
    }
}
