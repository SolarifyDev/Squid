using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Identity;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums.Events;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;
using Squid.Message.Requests.Events;
using Xunit.Abstractions;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Lists with 5,000 projects and 500 people: every person owns ten projects through a role of their own on each, one person owns 2,500, one
/// is only a member of the space, half of the projects are private and fifty are open. The bound is far above what a list takes, and far below what reading per project or per grant costs.
/// </summary>
public class ProjectAccessAtScaleTests : IntegrationTestBase<ProjectAccessAtScaleTests>
{
    private const int FirstPerson = 20000;
    private const int OwnerOfHalf = 30000;
    private const int WideRoleHolder = 30001;
    private const int Member = 30002;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    private readonly ITestOutputHelper _output;

    public ProjectAccessAtScaleTests(ITestOutputHelper output) : base("ProjectAccessAtScale", "squid_it_project_access_at_scale")
    {
        _output = output;
    }

    [Fact]
    public async Task Lists_StayFast_WithFiveThousandProjectsAndFiveHundredPeople()
    {
        await SeedAsync();

        foreach (var (person, visible) in new[] { (FirstPerson, 10), (OwnerOfHalf, 2500), (WideRoleHolder, 2500), (Member, 50) })
        {
            await ProjectPageAsync(person);

            (await MeasuredAsync($"{person} projects", () => ProjectPageAsync(person))).ShouldBe(visible);
            await MeasuredAsync($"{person} groups", async () => (await As(person, m => m.RequestAsync<GetProjectGroupsRequest, GetProjectGroupsResponse>(new GetProjectGroupsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).Data.Count);

            // The history needs a role.
            if (person == Member) continue;

            await MeasuredAsync($"{person} events", async () => (await As(person, m => m.RequestAsync<GetEventsRequest, GetEventsResponse>(new GetEventsRequest { SpaceId = 1, Take = 50 }))).Data.Events.Count);
        }
    }

    // Asked on every request of everybody but administrators: its cost follows the number of spaces with a private or open project, not of projects.
    [Fact]
    public async Task SpacesWithPrivateOrOpenProjects_AreFound_WithoutReadingEverySetting()
    {
        await SeedAsync();

        await Run<SquidDbContext, IProjectAccessReader>(async (db, reader) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();

            var inUse = await reader.GetInUseAsync([400000], CancellationToken.None);
            var rowsRead = await db.Database.SqlQuery<long>($"SELECT (SELECT pg_stat_get_xact_tuples_returned('project_access'::regclass)) + (SELECT sum(pg_stat_get_xact_tuples_returned(indexrelid)) FROM pg_index WHERE indrelid = 'project_access'::regclass)::bigint AS \"Value\"").SingleAsync();

            inUse.SpacesWithPrivateProjects.ShouldBe([1]);
            inUse.SpacesWithOpenProjects.ShouldBe([1]);
            inUse.SpacesOfTeams.ShouldBe([1]);
            rowsRead.ShouldBeInRange(1, 10, "2,550 settings are stored, of two kinds in one space");
        });
    }

    private async Task<int> ProjectPageAsync(int person) => (await As(person, m => m.RequestAsync<GetProjectsRequest, GetProjectsResponse>(new GetProjectsRequest { SpaceId = 1, PageIndex = 1, PageSize = 50 }))).Data.Count;

    private async Task<int> MeasuredAsync(string name, Func<Task<int>> list)
    {
        var watch = Stopwatch.StartNew();
        var count = await list();

        _output.WriteLine($"{name}: {count} in {watch.ElapsedMilliseconds} ms");
        watch.Elapsed.ShouldBeLessThan(Bound, customMessage: $"{name}: a list must be narrowed inside its own query, not by a read per project or grant");

        return count;
    }

    private Task<T> As<T>(int person, Func<IMediator, Task<T>> send) => Run<IMediator, T>(send, builder => builder.RegisterInstance<ICurrentUser>(new Person(person)).SingleInstance());

    private sealed class Person(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"person-{id}";
        public bool IsInternal => false;
    }

    private async Task SeedAsync()
    {
        await Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope));

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var group = await builder.CreateProjectGroupAsync();
            var template = await builder.CreateProjectAsync(0, 0, group.Id, (await builder.CreateLifecycleAsync()).Id, "template");

            // Rows are copied from a project made the ordinary way, so a new required column does not break the seed.
            await db.Database.ExecuteSqlRawAsync($"""
                CREATE TEMP TABLE copied AS SELECT * FROM project WHERE id = {template.Id};
                ALTER TABLE copied ALTER COLUMN id DROP NOT NULL;
                DELETE FROM channel WHERE project_id = {template.Id};
                DELETE FROM project WHERE id = {template.Id};
                INSERT INTO project SELECT (jsonb_populate_record(c, jsonb_build_object('id', 100000 + n, 'name', 'project ' || n, 'slug', 'project-' || n))).* FROM copied c, generate_series(1, 5000) n;
                INSERT INTO project_access (project_id, space_id, access) SELECT 100000 + n, 1, CASE WHEN n % 2 = 0 THEN 1 ELSE 2 END FROM generate_series(1, 5000) n WHERE n % 2 = 0 OR n % 100 = 1;
                INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, created_date, last_modified_date) SELECT id, 'person' || id, 'PERSON' || id, 'Person', 'unused', now(), now() FROM (SELECT {FirstPerson} + n AS id FROM generate_series(0, 499) n UNION ALL VALUES ({OwnerOfHalf}), ({WideRoleHolder}), ({Member})) p;
                INSERT INTO team (id, name, space_id) VALUES (400000, 'Members', 1);
                INSERT INTO team_member (team_id, user_id) VALUES (400000, {Member});
                INSERT INTO scoped_user_role (id, user_id, user_role_id, space_id, limited_to_projects) SELECT 100000 + n, {FirstPerson} + (n - 1) / 10, r.id, 1, true FROM user_role r, generate_series(1, 5000) n WHERE r.name = 'Project Contributor';
                INSERT INTO scoped_user_role (id, user_id, user_role_id, space_id, limited_to_projects) SELECT 200000 + n, {OwnerOfHalf}, r.id, 1, true FROM user_role r, generate_series(1, 2500) n WHERE r.name = 'Project Contributor';
                INSERT INTO scoped_user_role (id, user_id, user_role_id, space_id) SELECT 300000, {WideRoleHolder}, r.id, 1 FROM user_role r WHERE r.name = 'Project Contributor';
                INSERT INTO scoped_user_role_project (scoped_user_role_id, project_id) SELECT id, CASE WHEN id < 200000 THEN id ELSE id - 100000 END FROM scoped_user_role WHERE id < 300000 AND limited_to_projects;
                INSERT INTO event (space_id, project_id, category, occurred) SELECT 1, 100000 + (n % 5000) + 1, {(int)EventCategory.DocumentCreated}, now() FROM generate_series(1, 20000) n;
                ANALYZE;
                """);
        });
    }
}
