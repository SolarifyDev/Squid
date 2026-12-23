using System.Text.Json;
using Autofac;
using Halibut;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Caching.Redis;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Upgrade;
using Squid.IntegrationTests.Base;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Enums;
using Squid.Message.Enums.Caching;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Machines;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// What an agent can do and how its last upgrade ended are written to the machine row on their own, while other code holds the machine
/// it read before (a health check does so every time). Saving that machine must not put the older values back. Real Postgres and the
/// real health check; only the agent's answer is scripted, and the lock on the machine is always free.
/// </summary>
public class IntegrationMachineAgentStateKept : IntegrationTestBase<IntegrationMachineAgentStateKept>
{
    public IntegrationMachineAgentStateKept() : base("MachineAgentStateKept", "squid_it_machine_agent_state")
    {
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthCheck_LeavesWhatTheAgentCanDo_ForARestartedServerAndForOthers(bool hadOlderOnes)
    {
        var machineId = await InsertMachineAsync().ConfigureAwait(false);
        if (hadOlderOnes) await SaveCapabilitiesAsync(machineId, "1.0.0").ConfigureAwait(false);
        var before = await LoadSnapshotAsync(machineId).ConfigureAwait(false);

        var result = await Run<IMachineHealthCheckService, ManualHealthCheckResult>(s => s.ManualHealthCheckAsync(machineId), b => Register(b, new AnsweringAgent("2.0.0"))).ConfigureAwait(false);

        result.Successful.ShouldBeTrue(result.Detail);
        var after = await Run<IMachineRuntimeCapabilitiesPersistence, PersistedCapabilitiesSnapshot>(p => p.LoadIfNewerAsync(machineId, before?.UpdatedAt, default)).ConfigureAwait(false);
        after.ShouldNotBeNull("another server must see that there is something newer");
        after.Capabilities.AgentVersion.ShouldBe("2.0.0");
        after.Capabilities.SupportsScriptServiceV2.ShouldBeTrue();
        var hydrated = await Run<IMachineRuntimeCapabilitiesPersistence, IReadOnlyList<(int MachineId, MachineRuntimeCapabilities Capabilities)>>(p => p.LoadAllAsync(default)).ConfigureAwait(false);
        hydrated.Single(m => m.MachineId == machineId).Capabilities.AgentVersion.ShouldBe("2.0.0", "a restarted server fills its cache from here");
        (await LoadMachineAsync(machineId).ConfigureAwait(false)).HealthStatus.ShouldBe(MachineHealthStatus.Healthy);
    }

    // A check may take a minute. It saved the whole machine as it had read it: a line in the history each time, and an edit made meanwhile was gone.
    [Fact]
    public async Task HealthCheck_IsNoEdit_AndLeavesTheOneMadeWhileItRan()
    {
        var machineId = await InsertMachineAsync().ConfigureAwait(false);
        var agent = new AnsweringAgent("2.0.0", () => EditAsync(machineId, "[\"web\"]"));

        await Run<IMachineHealthCheckService, ManualHealthCheckResult>(s => s.ManualHealthCheckAsync(machineId), b => Register(b, agent)).ConfigureAwait(false);

        var machine = await LoadMachineAsync(machineId).ConfigureAwait(false);
        machine.HealthStatus.ShouldBe(MachineHealthStatus.Healthy);
        machine.HealthLastChecked.ShouldNotBeNull();
        machine.HealthDetail.ShouldContain("2.0.0");
        machine.Roles.ShouldBe("[\"web\"]");
        var edits = await Run<IRepository, int>(r => r.QueryNoTracking<Event>(e => e.MachineId == machineId && e.Category == EventCategory.DocumentModified).CountAsync()).ConfigureAwait(false);
        edits.ShouldBe(1, "only the edit is in the history");
    }

    [Fact]
    public async Task SavingAMachineReadEarlier_KeepsWhatWasStoredSince_AndStillSavesTheEdit()
    {
        var machineId = await InsertMachineAsync().ConfigureAwait(false);
        var readEarlier = await LoadMachineAsync(machineId).ConfigureAwait(false);
        await SaveCapabilitiesAsync(machineId, "2.0.0").ConfigureAwait(false);
        await Run<IUpgradeTracePersistence>(p => p.SaveAsync(machineId, new UpgradeTraceSnapshot { Log = "upgraded" }, default)).ConfigureAwait(false);
        var stored = await LoadMachineAsync(machineId).ConfigureAwait(false);

        readEarlier.Roles = "[\"web\"]";
        await Run<IMachineDataProvider>(p => p.UpdateMachineAsync(readEarlier)).ConfigureAwait(false);

        var saved = await LoadMachineAsync(machineId).ConfigureAwait(false);
        saved.Roles.ShouldBe("[\"web\"]");
        saved.RuntimeCapabilitiesJson.ShouldNotBeNull();
        saved.RuntimeCapabilitiesJson.ShouldBe(stored.RuntimeCapabilitiesJson);
        saved.RuntimeCapabilitiesUpdatedAt.ShouldBe(stored.RuntimeCapabilitiesUpdatedAt);
        saved.LastUpgradeTraceJson.ShouldNotBeNull();
        saved.LastUpgradeTraceJson.ShouldBe(stored.LastUpgradeTraceJson);
        saved.LastUpgradeTraceUpdatedAt.ShouldBe(stored.LastUpgradeTraceUpdatedAt);
    }

    [Fact]
    public async Task SavingAMachineReadBeforeAnUpgrade_DoesNotBringTheOldAgentsAbilitiesBack()
    {
        var machineId = await InsertMachineAsync().ConfigureAwait(false);
        await SaveCapabilitiesAsync(machineId, "1.0.0").ConfigureAwait(false);
        var readEarlier = await LoadMachineAsync(machineId).ConfigureAwait(false);
        await Run<IMachineRuntimeCapabilitiesPersistence>(p => p.InvalidateAsync(machineId, default)).ConfigureAwait(false);

        await Run<IMachineDataProvider>(p => p.UpdateMachineAsync(readEarlier)).ConfigureAwait(false);

        var dropped = await Run<IMachineRuntimeCapabilitiesPersistence, PersistedCapabilitiesSnapshot>(p => p.LoadIfNewerAsync(machineId, readEarlier.RuntimeCapabilitiesUpdatedAt, default)).ConfigureAwait(false);
        dropped.ShouldNotBeNull("other servers learn of the drop from the newer stamp");
        dropped.Capabilities.ShouldBeNull();
    }

    private static void Register(ContainerBuilder builder, AnsweringAgent agent)
    {
        var free = new Mock<IRedisSafeRunner>();
        free.Setup(r => r.ExecuteWithLockAsync(It.IsAny<string>(), It.IsAny<Func<Task<object>>>(), It.IsAny<TimeSpan?>(), It.IsAny<TimeSpan?>(), It.IsAny<TimeSpan?>(), It.IsAny<RedisServer>())).Returns((string _, Func<Task<object>> logic, TimeSpan? _, TimeSpan? _, TimeSpan? _, RedisServer _) => logic());

        builder.RegisterInstance(free.Object).As<IRedisSafeRunner>();
        builder.RegisterInstance(agent).As<IHalibutClientFactory>();
    }

    private Task SaveCapabilitiesAsync(int machineId, string agentVersion)
        => Run<IMachineRuntimeCapabilitiesPersistence>(p => p.SaveAsync(machineId, new MachineRuntimeCapabilities { Os = "Linux", AgentVersion = agentVersion, SupportedServices = new[] { "IScriptService/v1" } }, default));

    private Task<PersistedCapabilitiesSnapshot> LoadSnapshotAsync(int machineId)
        => Run<IMachineRuntimeCapabilitiesPersistence, PersistedCapabilitiesSnapshot>(p => p.LoadIfNewerAsync(machineId, null, default));

    private Task<Machine> LoadMachineAsync(int machineId)
        => Run<IRepository, Machine>(r => r.QueryNoTracking<Machine>(m => m.Id == machineId).SingleAsync());

    private Task EditAsync(int machineId, string roles)
        => Run<IMachineDataProvider>(async provider =>
        {
            var machine = await provider.GetMachinesByIdAsync(machineId, default).ConfigureAwait(false);
            machine.Roles = roles;
            await provider.UpdateMachineAsync(machine).ConfigureAwait(false);
        });

    private async Task<int> InsertMachineAsync()
    {
        var name = $"agent-state-{Guid.NewGuid():N}";
        var machine = new Machine { Name = name, Slug = name, Roles = "[]", EnvironmentIds = "[]", SpaceId = 1, Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "TentaclePolling", SubscriptionId = name, Thumbprint = "AA11BB22" }) };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        return machine.Id;
    }

    private sealed class AnsweringAgent : IHalibutClientFactory, IAsyncCapabilitiesService
    {
        private readonly string _version;
        private readonly Func<Task> _meanwhile;

        public AnsweringAgent(string version, Func<Task> meanwhile = null) => (_version, _meanwhile) = (version, meanwhile ?? (() => Task.CompletedTask));

        public async Task<CapabilitiesResponse> GetCapabilitiesAsync(CapabilitiesRequest request)
        {
            await _meanwhile().ConfigureAwait(false);

            return new CapabilitiesResponse { AgentVersion = _version, SupportedServices = new List<string> { "IScriptService/v1", ScriptServiceCapabilities.V2 }, Metadata = new Dictionary<string, string> { ["os"] = "Linux" } };
        }

        public IAsyncCapabilitiesService CreateCapabilitiesClient(ServiceEndPoint endpoint) => this;

        public IAsyncScriptService CreateClient(ServiceEndPoint endpoint) => throw new NotSupportedException();

        public IAsyncClientFileTransferService CreateFileTransferClient(ServiceEndPoint endpoint) => throw new NotSupportedException();
    }
}
