using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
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

    [Fact]
    public async Task AlreadyDeletedRelease_AnswersNotFound()
    {
        var seeded = await SeedAsync();

        await DeleteAsync(seeded.ReleaseId);

        await Should.ThrowAsync<ReleaseNotFoundException>(() => DeleteAsync(seeded.ReleaseId));

        (await DeletionEventsAsync(seeded.ReleaseId)).ShouldHaveSingleItem();
    }
}
