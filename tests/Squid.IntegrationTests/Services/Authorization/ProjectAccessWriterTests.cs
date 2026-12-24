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

        (await SetAsync(projectId, access)).ShouldBe(ProjectAccess.Open);
        (await StoredAsync()).ShouldBe([(projectId, SpaceOfTheProject, access)]);

        (await SetAsync(projectId, ProjectAccess.FollowsSpace)).ShouldBe(access);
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

        (await SetAsync(projectId, access)).ShouldBeNull();

        (await StoredAsync()).ShouldBe([(projectId, SpaceOfTheProject, ProjectAccess.Private)]);
    }

    [Theory]
    [InlineData(ProjectAccess.Open)]
    [InlineData(ProjectAccess.FollowsSpace)]
    public async Task ASettingAskedForDuringADeletion_WaitsAndFindsNoProject(ProjectAccess access)
    {
        var projectId = await SeedAsync();
        await SetAsync(projectId, ProjectAccess.Private);

        (await AskedForDuringAsync(db => DeleteAsync(db, projectId), () => SetAsync(projectId, access))).ShouldBeNull();

        (await StoredAsync()).ShouldBe([(projectId, SpaceOfTheProject, ProjectAccess.Private)]);
    }

    [Fact]
    public async Task ADeletionAskedForDuringASetting_WaitsAndLeavesTheSetting()
    {
        var projectId = await SeedAsync();

        await Run<IRepository, IProjectAccessWriter>(async (repository, writer) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            await writer.SetAsync(projectId, ProjectAccess.Private, CancellationToken.None);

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
            await writer.SetAsync(projectId, ProjectAccess.Open, CancellationToken.None);

            var later = Task.Run(() => SetAsync(projectId, ProjectAccess.FollowsSpace));
            await ShouldWaitAsync(later);

            await transaction.CommitAsync();
            (await later).ShouldBe(ProjectAccess.Open, "it was asked for before the other was written, and sees it all the same");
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
            await writer.SetAsync(projectId, ProjectAccess.Private, CancellationToken.None);
            await transaction.RollbackAsync();
        });

        (await StoredAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutATransaction_NothingIsWritten()
    {
        var projectId = await SeedAsync();

        await Should.ThrowAsync<InvalidOperationException>(() => Run<IProjectAccessWriter>(writer => writer.SetAsync(projectId, ProjectAccess.Private, CancellationToken.None)));

        (await StoredAsync()).ShouldBeEmpty();
    }

    // The group decides who reaches a project, so both have to be there afterwards.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASettingAndAMoveAtOnce_AreBothKept(bool moveFirst)
    {
        const int elsewhere = 4711;
        var projectId = await SeedAsync();

        await Run<IRepository, IProjectAccessWriter, SquidDbContext>(async (repository, writer, db) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            if (moveFirst) await MoveAsync(db); else await writer.SetAsync(projectId, ProjectAccess.Private, CancellationToken.None);

            var other = Task.Run(() => moveFirst ? SetAsync(projectId, ProjectAccess.Private) : Run<SquidDbContext>(MoveAsync));
            await ShouldWaitAsync(other);

            await transaction.CommitAsync();
            await other;
        });

        (await StoredAsync()).ShouldBe([(projectId, SpaceOfTheProject, ProjectAccess.Private)]);
        (await Run<SquidDbContext, int>(db => db.Set<Project>().Where(p => p.Id == projectId).Select(p => p.ProjectGroupId).SingleAsync())).ShouldBe(elsewhere);

        Task MoveAsync(SquidDbContext db) => db.Set<Project>().Where(p => p.Id == projectId).ExecuteUpdateAsync(set => set.SetProperty(p => p.ProjectGroupId, elsewhere));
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

    private async Task<ProjectAccess?> SetAsync(int projectId, ProjectAccess access)
    {
        ProjectAccess? before = null;

        await Run<IRepository, IProjectAccessWriter>(async (repository, writer) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();
            before = await writer.SetAsync(projectId, access, CancellationToken.None);
            await transaction.CommitAsync();
        });

        return before;
    }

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
