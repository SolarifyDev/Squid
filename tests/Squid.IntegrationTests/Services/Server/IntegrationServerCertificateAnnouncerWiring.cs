using System.Text.Json;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;

namespace Squid.IntegrationTests.Services.Server;

/// <summary>Real Postgres and DI: the container supplies the real announcer to both agent health-check strategies, and an agent's trust report survives the machine row.</summary>
public class IntegrationServerCertificateAnnouncerWiring : IntegrationTestBase<IntegrationServerCertificateAnnouncerWiring>
{
    public IntegrationServerCertificateAnnouncerWiring() : base("ServerCertificateAnnouncerWiring", "squid_it_server_cert_announcer")
    {
    }

    // The strategies take the announcer as an optional parameter, so a registration gap would silently turn rotation off: pin that DI really supplies it.
    [Fact]
    public async Task BothAgentHealthCheckStrategies_AreWiredWithTheRealAnnouncer_ByTheContainer()
    {
        await Run<Squid.Core.Services.DeploymentExecution.Tentacle.TentacleHealthCheckStrategy, Squid.Core.Services.DeploymentExecution.Kubernetes.KubernetesAgentHealthCheckStrategy, IServerCertificateAnnouncer>((tentacle, kubernetes, announcer) =>
        {
            AnnouncerOf(tentacle).ShouldBeOfType<ServerCertificateAnnouncer>();
            AnnouncerOf(kubernetes).ShouldBeOfType<ServerCertificateAnnouncer>();
            announcer.ShouldBeOfType<ServerCertificateAnnouncer>();

            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    [Fact]
    public async Task TheTrustReport_IsStoredWithTheMachinesCapabilities_AndReadBackOnLoad()
    {
        var machineId = await InsertMachineAsync().ConfigureAwait(false);

        await Run<IMachineRuntimeCapabilitiesPersistence>(p => p.SaveAsync(machineId, new MachineRuntimeCapabilities { Os = "Linux", ServerTrust = "AA,BB" }, default)).ConfigureAwait(false);

        var loaded = await Run<IMachineRuntimeCapabilitiesPersistence, IReadOnlyList<(int MachineId, MachineRuntimeCapabilities Capabilities)>>(p => p.LoadAllAsync(default)).ConfigureAwait(false);

        loaded.Single(r => r.MachineId == machineId).Capabilities.ServerTrust.ShouldBe("AA,BB");
    }

    private async Task<int> InsertMachineAsync()
    {
        var machineId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var machine = new Machine { Name = $"ann-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[]", Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "TentaclePolling", SubscriptionId = $"sub-{Guid.NewGuid():N}", Thumbprint = "AA11" }), SpaceId = 1, Slug = $"ann-{Guid.NewGuid():N}"[..20] };

            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            machineId = machine.Id;
        }).ConfigureAwait(false);

        return machineId;
    }

    private static object AnnouncerOf(object strategy)
        => strategy.GetType().GetField("_certificateAnnouncer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(strategy);
}
