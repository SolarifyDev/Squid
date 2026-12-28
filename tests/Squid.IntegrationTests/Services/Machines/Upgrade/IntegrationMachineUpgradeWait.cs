using System.Text.Json;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.LiveEvents.Relays;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.System;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums.Machines;
using Squid.Message.Requests.Machines;

namespace Squid.IntegrationTests.Services.Machines.Upgrade;

/// <summary>
/// Fidelity: HIGH, but for the agent, whose reports are put where a health check puts them. Real Postgres and Redis and the production container: calls that wait here for an upgrade that another server sends and hears. The fallback
/// read is a minute away, so a wait only ends in time because the other server said so.
/// </summary>
[Collection(SharedRedisCollection.Name)]
public sealed class IntegrationMachineUpgradeWait : IntegrationTestBase<IntegrationMachineUpgradeWait>, IDisposable
{
    private const string DatabaseName = "squid_it_upgrade_wait";

    private static readonly SqlCounter Sql = new();
    private static readonly DateTimeOffset Previous = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset This = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly CancellationTokenSource _closing = new(TimeSpan.FromMinutes(1));
    private readonly RedisLiveRelay _relay;
    private readonly LiveSignal _otherServer;

    public IntegrationMachineUpgradeWait() : base("UpgradeWait", DatabaseName, Register)
    {
        _relay = new RedisLiveRelay(TestRedis.Setting);
        _otherServer = new LiveSignal(_relay);
    }

    private static void Register(ContainerBuilder builder)
    {
        builder.Register(c => new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(c.Resolve<SquidConnectionString>().Value) { Database = TestDatabaseNames.ForProcess(DatabaseName), ConnectionIdleLifetime = 2, ConnectionPruningInterval = 1 }.ToString()).UseSnakeCaseNamingConvention().AddInterceptors(Sql).Options).As<DbContextOptions<SquidDbContext>>().SingleInstance();
        builder.Register(c => new SquidDbContext(c.Resolve<DbContextOptions<SquidDbContext>>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();
        TestRedis.Register(builder);
        builder.RegisterInstance(new LiveEventSetting { FallbackReadMilliseconds = 60_000 });
    }

    [Fact]
    public async Task AnUpgradeSentByAnotherServer_IsWaitedForToItsEnd_AndTheOneBeforeIsNot()
    {
        var machineId = await InsertMachineAsync();
        await ReportAsync(machineId, "SUCCESS", Previous);
        await Run<IUpgradeDispatchMetadataStore>(store => store.WriteAsync(machineId, new UpgradeDispatchMetadata { TargetVersion = "1.9.16", PreviousStartedAt = Previous }, TimeSpan.FromMinutes(1), CancellationToken.None));

        (await WaitAsync(machineId, seconds: 1)).State.ShouldBe(MachineUpgradeState.Starting, "what the machine reports is the upgrade before");

        await TestRedis.UntilHeardAsync(_otherServer, CurrentScope.Resolve<ILiveWatcher>());
        var wait = WaitAsync(machineId);
        await UntilQuietAsync(machineId);
        await ReportAsync(machineId, "SWAPPED", This);
        await Run<IUpgradeDispatchMetadataStore>(store => store.DeleteAsync(machineId, CancellationToken.None));
        _otherServer.Changed(LiveTopic.MachineUpgrade(machineId));
        await UntilQuietAsync(machineId);
        wait.IsCompleted.ShouldBeFalse("the agent only restarts");
        await ReportAsync(machineId, "SUCCESS", This);
        _otherServer.Changed(LiveTopic.MachineUpgrade(machineId));

        var answer = await wait.WaitAsync(TimeSpan.FromSeconds(10));
        (answer.State, answer.StartedAt).ShouldBe((MachineUpgradeState.Finished, This));
        (await WaitAsync(machineId, seconds: 1, after: This)).State.ShouldBe(MachineUpgradeState.NotReported);
    }

    [Fact]
    public async Task OneChange_IsAReadOrTwo_HoweverManyCallsWait_AndNoneIsReadInBetween()
    {
        const int callers = 50;
        var machineId = await InsertMachineAsync();
        await ReportAsync(machineId, "IN_PROGRESS", This);
        var waits = Enumerable.Range(0, callers).Select(_ => WaitAsync(machineId)).ToList();
        await UntilQuietAsync(machineId);
        var before = Sql.SelectsOf(machineId);
        before.ShouldBeLessThanOrEqualTo(4, "they share the look they begin with");

        await Task.Delay(TimeSpan.FromSeconds(3));
        Sql.SelectsOf(machineId).ShouldBe(before, "nobody asks again while nothing changed");

        await ReportAsync(machineId, "SUCCESS", This);
        CurrentScope.Resolve<ILiveSignal>().Changed(LiveTopic.MachineUpgrade(machineId));

        (await Task.WhenAll(waits)).ShouldAllBe(answer => answer.State == MachineUpgradeState.Finished);
        (Sql.SelectsOf(machineId) - before).ShouldBeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task ACancelledCall_EndsAtOnce_AndLeavesTheOthersWaiting()
    {
        var machineId = await InsertMachineAsync();
        await ReportAsync(machineId, "IN_PROGRESS", This);
        using var leaving = new CancellationTokenSource();
        var left = WaitAsync(machineId, ct: leaving.Token);
        var stays = WaitAsync(machineId);
        await UntilQuietAsync(machineId);

        await leaving.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => left.WaitAsync(TimeSpan.FromSeconds(5)));

        await ReportAsync(machineId, "FAILED", This);
        CurrentScope.Resolve<ILiveSignal>().Changed(LiveTopic.MachineUpgrade(machineId));
        (await stays).Status.ShouldBe("FAILED");
    }

    private Task<MachineUpgradeProgressDto> WaitAsync(int machineId, int seconds = 25, DateTimeOffset? after = null, CancellationToken ct = default)
        => Run<IMachineUpgradeWaiter, MachineUpgradeProgressDto>(waiter => waiter.WaitAsync(new WaitMachineUpgradeRequest { MachineId = machineId, WaitSeconds = seconds, AfterStartedAt = after }, ct == default ? _closing.Token : ct));

    private Task ReportAsync(int machineId, string status, DateTimeOffset startedAt) => Run<IUpgradeTracePersistence>(traces => traces.SaveAsync(machineId, new UpgradeTraceSnapshot { Status = new UpgradeStatusPayload { Status = status, StartedAt = startedAt, TargetVersion = "1.9.16" } }, CancellationToken.None));

    private static async Task UntilQuietAsync(int machineId)
    {
        for (var reads = -1; reads < 1 || reads != Sql.SelectsOf(machineId); await Task.Delay(800)) reads = Sql.SelectsOf(machineId);
    }

    private async Task<int> InsertMachineAsync()
    {
        var name = $"wait-{Guid.NewGuid():N}";
        var machine = new Machine { Id = Random.Shared.Next(1_000_000, int.MaxValue), Name = name, Slug = name, Roles = "[]", EnvironmentIds = "[]", SpaceId = 1, Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "TentaclePolling", SubscriptionId = name, Thumbprint = "AA11BB22" }) };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return machine.Id;
    }

    public new void Dispose()
    {
        _closing.Cancel();
        _relay.Dispose();
        base.Dispose();
    }
}
