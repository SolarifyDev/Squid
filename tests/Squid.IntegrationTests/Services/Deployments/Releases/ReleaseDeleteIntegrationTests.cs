using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Enums.Events;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Deployments.Releases;

/// <summary>
/// Deleting a release against real Postgres: a release with deployment history is refused and everything stays, an undeployed release is
/// deleted with its selected packages, and only the successful delete leaves a DocumentDeleted audit event (Release is an audited document).
/// </summary>
public class ReleaseDeleteIntegrationTests : IntegrationTestBase<ReleaseDeleteIntegrationTests>
{
    private const int SpaceId = 1;
    private const int SelectedPackages = 2;

    public ReleaseDeleteIntegrationTests() : base("ReleaseDelete", "squid_it_release_delete")
    {
    }

    private sealed record SeededRelease(int ProjectId, int ChannelId, int EnvironmentId, int ReleaseId);

    private async Task<SeededRelease> SeedAsync()
    {
        SeededRelease seeded = null;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var environment = await builder.CreateEnvironmentAsync($"Delete release {suffix}");
            var variableSet = await builder.CreateVariableSetAsync();
            var project = await builder.CreateProjectAsync(variableSet.Id);
            var channel = await repository.FirstOrDefaultAsync<Channel>(c => c.ProjectId == project.Id && c.IsDefault);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, $"1.0.{suffix}");

            await repository.InsertAllAsync(Enumerable.Range(1, SelectedPackages).Select(i => new ReleaseSelectedPackage
            {
                ReleaseId = release.Id, FeedId = 1, ActionName = $"Deploy {i}", Version = "1.0.0"
            }));

            await unitOfWork.SaveChangesAsync();

            seeded = new SeededRelease(project.Id, channel.Id, environment.Id, release.Id);
        });

        return seeded;
    }

    private Task DeployAsync(SeededRelease seeded) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var builder = new TestDataBuilder(repository, unitOfWork);
        var task = await builder.CreateServerTaskAsync();

        await builder.CreateDeploymentAsync(seeded.ProjectId, seeded.EnvironmentId, seeded.ReleaseId, task.Id, seeded.ChannelId);
    });

    private Task DeleteAsync(int releaseId) => Run<IReleaseService>(release => release.DeleteReleaseAsync(new DeleteReleaseCommand { SpaceId = SpaceId, ReleaseId = releaseId }, CancellationToken.None));

    private Task<bool> ReleaseExistsAsync(int releaseId) => Run<IRepository, bool>(repository => repository.QueryNoTracking<ReleaseEntity>(r => r.Id == releaseId).AnyAsync());

    private Task<int> SelectedPackageCountAsync(int releaseId) => Run<IRepository, int>(repository => repository.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == releaseId).CountAsync());

    private Task<List<Event>> DeletionEventsAsync(int releaseId) => Run<IRepository, List<Event>>(repository => repository.QueryNoTracking<Event>(e => e.Category == EventCategory.DocumentDeleted && e.ReleaseId == releaseId).ToListAsync());

    [Fact]
    public async Task DeployedRelease_IsRefused_AndKeepsTheReleaseAndItsSelectedPackages_WithoutAnAuditEvent()
    {
        var seeded = await SeedAsync();

        await DeployAsync(seeded);

        var error = await Should.ThrowAsync<ReleaseHasDeploymentsException>(() => DeleteAsync(seeded.ReleaseId));

        error.ReleaseId.ShouldBe(seeded.ReleaseId);
        error.Message.ShouldContain("cannot be deleted manually");
        (await ReleaseExistsAsync(seeded.ReleaseId)).ShouldBeTrue();
        (await SelectedPackageCountAsync(seeded.ReleaseId)).ShouldBe(SelectedPackages);
        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task UndeployedRelease_IsDeleted_WithItsSelectedPackages_AndLeavesADocumentDeletedEvent()
    {
        var seeded = await SeedAsync();

        await DeleteAsync(seeded.ReleaseId);

        (await ReleaseExistsAsync(seeded.ReleaseId)).ShouldBeFalse();
        (await SelectedPackageCountAsync(seeded.ReleaseId)).ShouldBe(0);

        var deleted = (await DeletionEventsAsync(seeded.ReleaseId)).ShouldHaveSingleItem();

        deleted.SpaceId.ShouldBe(SpaceId);
        deleted.ProjectId.ShouldBe(seeded.ProjectId);
        deleted.ReferencesJson.ShouldContain("Release");
        deleted.ReferencesJson.ShouldContain(seeded.ReleaseId.ToString());
    }

    // Observe actual waiters, not elapsed time: both deletes must have passed the initial existence check.
    private static async Task WaitForReleaseLocksAsync(IRepository repository, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await repository.Database.SqlQuery<int>($"""
                   SELECT count(DISTINCT pid)::int AS "Value" FROM pg_locks
                   WHERE database = (SELECT oid FROM pg_database WHERE datname = current_database())
                     AND relation = 'release'::regclass AND mode = 'RowShareLock'
                     AND cardinality(pg_blocking_pids(pid)) > 0
                   """).SingleAsync(timeout.Token) < count)
            await Task.Delay(20, timeout.Token);
    }

    [Fact]
    public async Task ConcurrentDeletes_OneSucceeds_OneFindsNothing_AndOnlyOneDeletionIsAudited()
    {
        var seeded = await SeedAsync();
        await Run<IRepository>(async repository =>
        {
            await using var gate = await repository.Database.BeginTransactionAsync();
            await repository.SqlQueryRawAsync<int>("SELECT 1 FROM release WHERE id = {0} FOR SHARE", seeded.ReleaseId);

            var first = Record.ExceptionAsync(() => DeleteAsync(seeded.ReleaseId));
            var second = Record.ExceptionAsync(() => DeleteAsync(seeded.ReleaseId));
            await WaitForReleaseLocksAsync(repository, 2);
            await gate.CommitAsync();

            var results = await Task.WhenAll(first, second);
            results.Count(error => error == null).ShouldBe(1);
            results.Single(error => error != null).ShouldBeOfType<ReleaseNotFoundException>();
        });

        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldHaveSingleItem();
        (await SelectedPackageCountAsync(seeded.ReleaseId)).ShouldBe(0);
    }

    private static Task AddDeploymentAsync(IDeploymentDataProvider provider, SeededRelease seeded) =>
        provider.AddDeploymentWithTaskAsync(new Deployment
        {
            Name = "Concurrent deployment", SpaceId = SpaceId, ProjectId = seeded.ProjectId, EnvironmentId = seeded.EnvironmentId,
            ReleaseId = seeded.ReleaseId, ChannelId = seeded.ChannelId, Json = "{}", CreatedDate = DateTimeOffset.UtcNow
        }, new ServerTask
        {
            Name = "Deploy", Description = "Concurrent deployment", State = "Pending", ServerTaskType = "Deploy",
            BusinessProcessState = "Queued", ConcurrencyTag = "deploy", SpaceId = SpaceId, ProjectId = seeded.ProjectId,
            EnvironmentId = seeded.EnvironmentId, QueueTime = DateTimeOffset.UtcNow, LastModifiedDate = DateTimeOffset.UtcNow
        });

    [Fact]
    public async Task DeploymentCommitsWhileDeleteWaits_DeleteRechecksHistoryAndRefuses()
    {
        var seeded = await SeedAsync();
        await Run<IRepository, IDeploymentDataProvider>(async (repository, provider) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            await AddDeploymentAsync(provider, seeded);
            var delete = Record.ExceptionAsync(() => DeleteAsync(seeded.ReleaseId));
            await WaitForReleaseLocksAsync(repository, 1);
            await transaction.CommitAsync();
            (await delete).ShouldBeOfType<ReleaseHasDeploymentsException>();
        });

        (await ReleaseExistsAsync(seeded.ReleaseId)).ShouldBeTrue();
        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteCommitsWhileDeploymentWaits_NoOrphanTaskOrDeploymentIsWritten()
    {
        var seeded = await SeedAsync();
        await Run<IRepository>(async repository =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            await repository.ExecuteDeleteAsync<ReleaseEntity>(r => r.Id == seeded.ReleaseId, CancellationToken.None);
            var create = Record.ExceptionAsync(() => Run<IDeploymentDataProvider>(provider => AddDeploymentAsync(provider, seeded)));
            await WaitForReleaseLocksAsync(repository, 1);
            await transaction.CommitAsync();
            (await create).ShouldBeOfType<DeploymentEntityNotFoundException>();
            (await repository.QueryNoTracking<Deployment>(d => d.ReleaseId == seeded.ReleaseId).AnyAsync()).ShouldBeFalse();
            (await repository.QueryNoTracking<ServerTask>(t => t.ProjectId == seeded.ProjectId).AnyAsync()).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task AlreadyDeletedRelease_AnswersNotFound()
    {
        var seeded = await SeedAsync();

        await DeleteAsync(seeded.ReleaseId);

        await Should.ThrowAsync<ReleaseNotFoundException>(() => DeleteAsync(seeded.ReleaseId));

        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldHaveSingleItem();
    }
}
