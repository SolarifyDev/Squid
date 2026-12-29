using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Halibut;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.LiveEvents.Relays;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Core.Settings.LiveEvents;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Models.Machines;

namespace Squid.IntegrationTests.Services.Machines.Upgrade;

/// <summary>
/// Fidelity: HIGH, but for the agent, whose answers are scripted. Two servers share a real Postgres and Redis. The other one runs the production poll and health check of an upgrade with a memory, a signal and a Redis
/// connection of its own; this one is the container, and hears of the upgrade only what the other one left for it.
/// </summary>
[Collection(Squid.IntegrationTests.Helpers.SharedRedisCollection.Name)]
public sealed class IntegrationUpgradeAcrossServers : IntegrationTestBase<IntegrationUpgradeAcrossServers>
{
    private static readonly DateTimeOffset PreviousRun = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ThisRun = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly CancellationTokenSource _closing = new(TimeSpan.FromSeconds(30));

    public IntegrationUpgradeAcrossServers() : base("UpgradeAcrossServers", "squid_it_upgrade_across_servers", Register)
    {
    }

    // The fallback read is a minute away: what is seen in time, the other server told.
    private static void Register(ContainerBuilder builder)
    {
        TestRedis.Register(builder);
        builder.RegisterInstance(new LiveEventSetting { FallbackReadMilliseconds = 60_000 });
    }

    [Fact]
    public async Task WhoFollowsHere_SeesTheUpgradeToItsEnd_ThoughOnlyTheOtherServerHearsTheAgent()
    {
        var machine = await InsertMachineAsync();
        var agent = new ScriptedAgent(Report("IN_PROGRESS", ThisRun, "Downloading", "start"), Report("SWAPPED", ThisRun, "Downloading\nRestarting", "start", "swap"), Report("SUCCESS", ThisRun, "Downloading\nRestarting\nHealthy", "start", "swap", "done"));
        await using var following = CurrentScope.Resolve<IMachineUpgradeFeed>().FollowAsync(machine.Id, _closing.Token).GetAsyncEnumerator(_closing.Token);
        (await NextAsync(following)).Log.ShouldBeEmpty();
        using var other = new OtherServer(this, machine, agent);
        await TestRedis.UntilHeardAsync(other.Signal, CurrentScope.Resolve<ILiveWatcher>());

        var poll = NewPoll(machine.Id);
        var shown = new List<string>();

        while (poll != null)
        {
            poll = await other.PollAsync(poll);
            shown.Add((await NextAsync(following)).Log);
        }

        shown.ShouldBe(["Downloading", "Downloading\nRestarting", "Downloading\nRestarting\nHealthy"]);
        CurrentScope.Resolve<IUpgradeEventTimelineStore>().Get(machine.Id).ShouldBeEmpty("this server never heard the agent itself");
    }

    // The next poll may run on any server, and the agent cannot be reached while it restarts.
    [Fact]
    public async Task APollWhoseProbeFails_GoesOn_ThoughItsServerStillRemembersHowThePreviousUpgradeEnded()
    {
        var machine = await InsertMachineAsync();
        using var second = new OtherServer(this, machine, new ScriptedAgent(Report("SUCCESS", PreviousRun, "old", "done")));
        await second.ProbeAsync();
        using var first = new OtherServer(this, machine, new ScriptedAgent(Report("IN_PROGRESS", ThisRun, "Downloading", "start")));

        var afterFirst = await first.PollAsync(NewPoll(machine.Id));
        var afterSecond = await second.PollAsync(afterFirst);

        afterFirst.SawThisRun.ShouldBeTrue();
        afterSecond.ShouldNotBeNull("the outcome of the run before is not this one's");
    }

    private static UpgradeProgressPoll NewPoll(int machineId) => new() { MachineId = machineId, FirstSignDeadline = DateTimeOffset.UtcNow.AddMinutes(5), Deadline = DateTimeOffset.UtcNow.AddMinutes(5), BaselineStartedAt = PreviousRun };

    private static async Task<MachineUpgradeLiveDto> NextAsync(IAsyncEnumerator<LiveEvent> feed)
    {
        (await feed.MoveNextAsync()).ShouldBeTrue();

        return JsonSerializer.Deserialize<MachineUpgradeLiveDto>(feed.Current.Data.Span, JsonSerializerOptions.Web);
    }

    private static Dictionary<string, string> Report(string status, DateTimeOffset startedAt, string log, params string[] steps) => new()
    {
        ["upgradeStatus"] = JsonSerializer.Serialize(new { schemaVersion = 2, status, startedAt, updatedAt = startedAt }),
        ["upgradeEvents"] = string.Join('\n', steps.Select(kind => JsonSerializer.Serialize(new { t = startedAt, phase = "A", kind, msg = kind }))),
        ["upgradeLog"] = log
    };

    private async Task<Machine> InsertMachineAsync()
    {
        var name = $"across-{Guid.NewGuid():N}";
        var machine = new Machine { Name = name, Slug = name, Roles = "[]", EnvironmentIds = "[]", SpaceId = 1, Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "TentaclePolling", SubscriptionId = name, Thumbprint = "AA11BB22" }) };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return machine;
    }

    private sealed class OtherServer : IDisposable
    {
        private readonly Machine _machine;
        private readonly ILifetimeScope _scope;
        private readonly RedisLiveRelay _relay;
        private readonly TentacleHealthCheckStrategy _healthCheck;
        private readonly Mock<IMachineHealthCheckService> _probes = new();
        private readonly Mock<ISquidBackgroundJobClient> _jobs = new();
        private UpgradeProgressPoll _next;

        public OtherServer(IntegrationUpgradeAcrossServers here, Machine machine, IHalibutClientFactory agent)
        {
            var memory = new InMemoryUpgradeEventTimelineStore();

            _machine = machine;
            _scope = here.CurrentScope.BeginLifetimeScope();
            _relay = new RedisLiveRelay(TestRedis.Setting);
            Signal = new LiveSignal(_relay);
            _healthCheck = new TentacleHealthCheckStrategy(agent, upgradeEventStore: memory, upgradeTracePersister: new UpgradeTracePersister(memory, _scope.Resolve<IUpgradeTracePersistence>(), new UpgradeTracePersistenceGate()));
            _probes.Setup(h => h.ManualHealthCheckAsync(machine.Id, It.IsAny<CancellationToken>())).Returns(async () => { await ProbeAsync(); return new ManualHealthCheckResult(); });
            _jobs.Setup(j => j.Schedule<IUpgradeProgressPoller>(It.IsAny<Expression<Func<IUpgradeProgressPoller, Task>>>(), It.IsAny<TimeSpan>(), It.IsAny<string>())).Callback<Expression<Func<IUpgradeProgressPoller, Task>>, TimeSpan, string>((call, _, _) => call.Compile()(new Scheduled(poll => _next = poll))).Returns("job");
        }

        public LiveSignal Signal { get; }

        public Task ProbeAsync() => _healthCheck.CheckHealthAsync(_machine, null, CancellationToken.None);

        /// <returns>The poll it scheduled after this one; null when it was the last.</returns>
        public async Task<UpgradeProgressPoll> PollAsync(UpgradeProgressPoll poll)
        {
            _next = null;

            await new UpgradeProgressPoller(_probes.Object, _scope.Resolve<IUpgradeTracePersistence>(), _jobs.Object, Signal).PollAsync(poll, CancellationToken.None);

            return _next;
        }

        public void Dispose()
        {
            _relay.Dispose();
            _scope.Dispose();
        }
    }

    private sealed class Scheduled(Action<UpgradeProgressPoll> take) : IUpgradeProgressPoller
    {
        public Task PollAsync(UpgradeProgressPoll poll, CancellationToken ct)
        {
            take(poll);

            return Task.CompletedTask;
        }
    }

    /// <summary>Answers each probe with the next report, and cannot be reached after the last.</summary>
    private sealed class ScriptedAgent(params Dictionary<string, string>[] reports) : IHalibutClientFactory, IAsyncCapabilitiesService
    {
        private readonly Queue<Dictionary<string, string>> _reports = new(reports);

        public Task<CapabilitiesResponse> GetCapabilitiesAsync(CapabilitiesRequest request)
            => _reports.TryDequeue(out var report) ? Task.FromResult(new CapabilitiesResponse { AgentVersion = "1.9.16", SupportedServices = ["IScriptService/v1"], Metadata = report }) : throw new HalibutClientException("The agent restarts");

        public IAsyncCapabilitiesService CreateCapabilitiesClient(ServiceEndPoint endpoint) => this;

        public IAsyncScriptService CreateClient(ServiceEndPoint endpoint) => throw new NotSupportedException();

        public IAsyncClientFileTransferService CreateFileTransferClient(ServiceEndPoint endpoint) => throw new NotSupportedException();
    }
}
