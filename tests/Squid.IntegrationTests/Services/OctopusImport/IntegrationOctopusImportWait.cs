using System.Threading;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.LiveEvents.Relays;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.System;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Constants;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Requests.OctopusImport;

namespace Squid.IntegrationTests.Services.OctopusImport;

/// <summary>
/// Fidelity: HIGH. Real Postgres and Redis and the production container: calls that wait here for an import that another server runs. The fallback read is a minute away, so a wait only ends in time because the other server said so.
/// </summary>
[Collection(SharedRedisCollection.Name)]
public sealed class IntegrationOctopusImportWait : IntegrationTestBase<IntegrationOctopusImportWait>, IDisposable
{
    private const string DatabaseName = "squid_it_octopus_import_wait";
    private const int SpaceId = 7;

    private static readonly SqlCounter Sql = new();

    private readonly CancellationTokenSource _closing = new(TimeSpan.FromMinutes(1));
    private readonly RedisLiveRelay _relay = new(TestRedis.Setting);
    private readonly LiveSignal _otherServer;

    public IntegrationOctopusImportWait() : base("OctopusImportWait", DatabaseName, Register)
    {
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
    public async Task AnImportOnAnotherServer_EndsEveryWaitAtOnce_WithARead_OrTwo()
    {
        const int callers = 50;
        var (sessionId, attemptId) = await SeedImportingAsync();
        await TestRedis.UntilHeardAsync(_otherServer, CurrentScope.Resolve<ILiveWatcher>());
        var waits = Enumerable.Range(0, callers).Select(_ => WaitAsync(sessionId)).ToList();
        await Task.Delay(TimeSpan.FromSeconds(3));
        var before = Sql.SelectsOf(sessionId);
        before.ShouldBeLessThanOrEqualTo(4, "they share the look they begin with");

        await Task.Delay(TimeSpan.FromSeconds(3));
        Sql.SelectsOf(sessionId).ShouldBe(before, "nobody asks again while nothing changed");

        await EndOnTheOtherServerAsync(sessionId, attemptId);

        (await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(10))).ShouldAllBe(import => import.State == OctopusImportRunState.Finished && import.SessionState == OctopusImportSessionState.Succeeded);
        (Sql.SelectsOf(sessionId) - before).ShouldBeLessThanOrEqualTo(4, "the end is told once or twice, the settle reads the session once itself");
    }

    // As the confirmation does it: the settle is committed, then the progress writer of the attempt is disposed.
    private async Task EndOnTheOtherServerAsync(Guid sessionId, Guid attemptId)
    {
        var tracker = new OctopusImportConfirmationProgressTracker(attemptId, [], new Dictionary<string, string>(), TimeProvider.System);
        await using var progress = new OctopusImportConfirmationProgress(CurrentScope, _otherServer).Start(sessionId, tracker);

        await Run<IOctopusImportSessionService>(sessions => sessions.SettleConfirmationAsync(sessionId, SpaceId, attemptId, OctopusImportSessionState.Succeeded, new OctopusImportSessionResultDto()));
        tracker.Finish(OctopusImportConfirmationStage.Succeeded);
    }

    private Task<OctopusImportRunDto> WaitAsync(Guid sessionId) => Run<IOctopusImportWaiter, OctopusImportRunDto>(waiter => waiter.WaitAsync(new WaitOctopusImportRequest { SpaceId = SpaceId, SessionId = sessionId, WaitSeconds = 25 }, _closing.Token));

    private async Task<(Guid SessionId, Guid AttemptId)> SeedImportingAsync()
    {
        var (sessionId, attemptId) = (Guid.NewGuid(), Guid.NewGuid());
        var session = new OctopusImportSession { SessionId = sessionId, DestinationSpaceId = SpaceId, OwnerUserId = CurrentUsers.InternalUser.Id, State = OctopusImportSessionState.Importing.ToString(), SourceSummaryJson = "{}", DataVersion = Guid.NewGuid().ToByteArray(), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), LastStateChangedAt = DateTimeOffset.UtcNow, ConfirmationAttemptId = attemptId, ImportHeartbeatAt = DateTimeOffset.UtcNow };

        await Run<IOctopusImportSessionDataProvider>(sessions => sessions.AddSessionAsync(session));

        return (sessionId, attemptId);
    }

    public new void Dispose()
    {
        _closing.Cancel();
        _relay.Dispose();
        base.Dispose();
    }
}
