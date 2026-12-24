using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Deployments.Project;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;

namespace Squid.IntegrationTests.Services.Authorization;

public class ProjectAccessWriterTests : IntegrationTestBase<ProjectAccessWriterTests>
{
    private const int SpaceOfTheProject = 7;

    public ProjectAccessWriterTests() : base("ProjectAccessWriter", "squid_it_project_access_writer")
    {
    }

    [Theory]
    [InlineData(ProjectAccess.Private)]
    [InlineData(ProjectAccess.Open)]
    public async Task ASetting_IsKeptInTheSpaceOfTheStoredProject_AndGoesWhenTheProjectFollowsItsSpaceAgain(ProjectAccess access)
    {
        var projectId = await SeedAsync();
        await Run<SquidDbContext>(db => db.Database.ExecuteSqlAsync($"INSERT INTO project_access (project_id, space_id, access) VALUES ({projectId}, 1, 2)"));

        (await SetAsync(projectId, access)).ShouldBeTrue();
        (await StoredAsync()).ShouldBe([(projectId, SpaceOfTheProject, access)]);

        (await SetAsync(projectId, ProjectAccess.FollowsSpace)).ShouldBeTrue();
        (await StoredAsync()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ProjectAccess.Open)]
    [InlineData(ProjectAccess.FollowsSpace)]
    public async Task AProjectThatIsGone_KeepsWhatItHad(ProjectAccess access)
    {
        var projectId = await SeedAsync();
        await SetAsync(projectId, ProjectAccess.Private);
        await Run<SquidDbContext>(db => DeleteAsync(db, projectId));

        (await SetAsync(projectId, access)).ShouldBeFalse();

        (await StoredAsync()).ShouldBe([(projectId, SpaceOfTheProject, ProjectAccess.Private)]);
    }

    [Theory]
    [InlineData(ProjectAccess.Open)]
    [InlineData(ProjectAccess.FollowsSpace)]
    public async Task ASettingAskedForDuringADeletion_WaitsAndFindsNoProject(ProjectAccess access)
    {
        var projectId = await SeedAsync();
        await SetAsync(projectId, ProjectAccess.Private);

        (await AskedForDuringAsync(db => DeleteAsync(db, projectId), () => SetAsync(projectId, access))).ShouldBeFalse();

        (await StoredAsync()).ShouldBe([(projectId, SpaceOfTheProject, ProjectAccess.Private)]);
    }

    [Fact]
    public async Task ADeletionAskedForDuringASetting_WaitsAndLeavesTheSetting()
    {
        var projectId = await SeedAsync();

        await Run<IRepository, IProjectAccessWriter>(async (repository, writer) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            await writer.TrySetAsync(projectId, ProjectAccess.Private, CancellationToken.None);

            var deletion = Task.Run(() => Run<IProjectDataProvider>(async projects => await projects.DeleteProjectsAsync(await projects.GetProjectsAsync([projectId]))));
            await ShouldWaitAsync(deletion);

            await transaction.CommitAsync();
            await deletion;
        });

        (await StoredAsync()).ShouldBe([(projectId, SpaceOfTheProject, ProjectAccess.Private)]);
        (await Run<SquidDbContext, bool>(db => db.Set<Project>().AnyAsync(p => p.Id == projectId))).ShouldBeFalse();
    }

    // The first setting is not there yet when the second is asked for.
    [Fact]
    public async Task OfTwoSettingsAtOnce_TheLaterOneStays()
    {
        var projectId = await SeedAsync();

        await Run<IRepository, IProjectAccessWriter>(async (repository, writer) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            await writer.TrySetAsync(projectId, ProjectAccess.Open, CancellationToken.None);

            var later = Task.Run(() => SetAsync(projectId, ProjectAccess.FollowsSpace));
            await ShouldWaitAsync(later);

            await transaction.CommitAsync();
            (await later).ShouldBeTrue();
        });

        (await StoredAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASettingInACallersTransaction_GoesWithIt()
    {
        var projectId = await SeedAsync();

        await Run<IRepository, IProjectAccessWriter>(async (repository, writer) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            await writer.TrySetAsync(projectId, ProjectAccess.Private, CancellationToken.None);
            await transaction.RollbackAsync();
        });

        (await StoredAsync()).ShouldBeEmpty();
    }

    private async Task<T> AskedForDuringAsync<T>(Func<SquidDbContext, Task> change, Func<Task<T>> ask)
    {
        var asked = Task.FromResult(default(T));

        await Run<SquidDbContext>(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await change(db);

            asked = Task.Run(ask);
            await ShouldWaitAsync(asked);

            await transaction.CommitAsync();
        });

        return await asked;
    }

    private static async Task ShouldWaitAsync(Task asked) => (await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(1)))).ShouldNotBe(asked, "it waits for the change being made");

    private static Task DeleteAsync(SquidDbContext db, int projectId) => db.Set<Project>().Where(p => p.Id == projectId).ExecuteDeleteAsync();

    private Task<bool> SetAsync(int projectId, ProjectAccess access) => Run<IProjectAccessWriter, bool>(writer => writer.TrySetAsync(projectId, access, CancellationToken.None));

    private async Task<List<(int ProjectId, int SpaceId, ProjectAccess Access)>> StoredAsync() => (await Run<SquidDbContext, List<ProjectAccessSetting>>(db => db.Set<ProjectAccessSetting>().AsNoTracking().ToListAsync())).Select(a => (a.ProjectId, a.SpaceId, a.Access)).ToList();

    private async Task<int> SeedAsync()
    {
        var id = 0;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            id = (await builder.CreateProjectAsync(0, 0, (await builder.CreateProjectGroupAsync()).Id, (await builder.CreateLifecycleAsync()).Id, "Shop")).Id;
            await db.Set<Project>().Where(p => p.Id == id).ExecuteUpdateAsync(set => set.SetProperty(p => p.SpaceId, SpaceOfTheProject));
        });

        return id;
    }
}
