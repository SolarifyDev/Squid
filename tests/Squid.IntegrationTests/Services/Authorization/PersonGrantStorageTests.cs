using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>How roles given to one person are stored, and that the upgrade adding them leaves every row an earlier version wrote as it was.</summary>
public class PersonGrantStorageTests : IntegrationTestBase<PersonGrantStorageTests>
{
    private const string Migration = "20261224_add_person_grants_and_project_access.sql";
    private const int Person = 8100;

    public PersonGrantStorageTests() : base("PersonGrantStorage", "squid_it_person_grant_storage")
    {
    }

    // The database is put back to the shape before the upgrade, filled as the old version filled it, and upgraded with the shipped script, twice.
    [Fact]
    public async Task Upgrade_KeepsEveryExistingGrantAndProject()
    {
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, Migration));

        await Run<SquidDbContext>(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE scoped_user_role DROP CONSTRAINT ck_scoped_user_role_one_holder;
                ALTER TABLE scoped_user_role DROP COLUMN user_id, DROP COLUMN limited_to_projects;
                ALTER TABLE scoped_user_role ALTER COLUMN team_id SET NOT NULL;
                DROP TABLE project_access;
                INSERT INTO user_role (id, name, is_built_in) VALUES (900, 'legacy', false);
                INSERT INTO team (id, name, space_id) VALUES (900, 'legacy', 1);
                INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) VALUES (901, 900, 900, NULL), (902, 900, 900, 1);
                INSERT INTO scoped_user_role_project (scoped_user_role_id, project_id) VALUES (902, 77);
                """);

            await db.Database.ExecuteSqlRawAsync(script);
            await db.Database.ExecuteSqlRawAsync(script);
        });

        var held = await Run<IScopedUserRoleDataProvider, List<ScopedUserRoleWithScope>>(p => p.GetWithScopesByHolderAsync(Person, [900]));

        held.OrderBy(h => h.Role.Id).Select(h => (h.Role.Id, h.Role.TeamId, h.Role.UserId, h.Role.UserRoleId, h.Role.SpaceId, h.Scope.LimitedToProjects, string.Join(',', h.Scope.ProjectIds), h.IsSpaceOwner))
            .ShouldBe([(901, 900, null, 900, null, false, "", false), (902, 900, null, 900, 1, false, "77", false)]);

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var project = await builder.CreateProjectAsync(0, 0, (await builder.CreateProjectGroupAsync()).Id, (await builder.CreateLifecycleAsync()).Id, "After the upgrade");

            (await db.Set<Project>().AnyAsync(p => p.Id == project.Id)).ShouldBeTrue();
            (await db.Set<ProjectAccessSetting>().AnyAsync()).ShouldBeFalse("no project is private or open until somebody makes it so");
        });
    }

    // An older server beside the upgraded database writes a project the way it always did, knows nothing of the setting, and leaves it when it deletes the project.
    [Fact]
    public async Task OlderServer_WritesAndDeletesAProject_WithoutTouchingItsAccess()
    {
        await Run<SquidDbContext>(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO project (id, name, slug, is_disabled, variable_set_id, deployment_process_id, project_group_id, lifecycle_id, auto_create_release, json, included_library_variable_set_ids, discrete_channel_release, space_id, last_modified_date) VALUES (900, 'old', 'old', false, 0, 0, 0, 0, false, '{{}}', '', false, 1, now());
                INSERT INTO project_access (project_id, space_id, access) VALUES (900, 1, 1);
                UPDATE project SET name = 'renamed' WHERE id = 900;
                DELETE FROM project WHERE id = 900;
                """);

            (await db.Set<ProjectAccessSetting>().AsNoTracking().SingleAsync()).ShouldBeEquivalentTo(new ProjectAccessSetting { ProjectId = 900, SpaceId = 1, Access = ProjectAccess.Private });
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ARole_IsHeldByExactlyOneTeamOrPerson(bool byTeam, bool byPerson)
    {
        var (teamId, roleId) = await SeedAsync();

        var ex = await Should.ThrowAsync<DbUpdateException>(() => Run<IScopedUserRoleDataProvider>(p => p.AddAsync(new ScopedUserRole { TeamId = byTeam ? teamId : null, UserId = byPerson ? Person : null, UserRoleId = roleId, SpaceId = 1 })));

        ((PostgresException)ex.InnerException).ConstraintName.ShouldBe("ck_scoped_user_role_one_holder");
    }

    [Fact]
    public async Task Holder_IsReadWithTheirOwnRolesAndTheirTeams_AndNobodyElses()
    {
        var (teamId, roleId) = await SeedAsync();
        var mine = await AddAsync(new ScopedUserRole { UserId = Person, UserRoleId = roleId, SpaceId = 1, LimitedToProjects = true });
        var teams = await AddAsync(new ScopedUserRole { TeamId = teamId, UserRoleId = roleId, SpaceId = 1 });
        await AddAsync(new ScopedUserRole { UserId = Person + 1, UserRoleId = roleId, SpaceId = 1 });

        var held = await Run<IScopedUserRoleDataProvider, List<ScopedUserRoleWithScope>>(p => p.GetWithScopesByHolderAsync(Person, [teamId]));

        held.Select(h => (h.Role.Id, h.Scope.LimitedToProjects)).OrderBy(h => h.Id).ShouldBe([(mine, true), (teams, false)]);
        (await Run<IScopedUserRoleDataProvider, List<int>>(p => p.GetUserRoleIdsByHolderAsync(Person, []))).ShouldBe([roleId]);
    }

    // Removing "a team's role" is guarded by the team, which a role held by one person does not have.
    [Fact]
    public async Task RemovingATeamsRole_NeverRemovesAPersons_WhichIsPlacedInItsOwnSpace()
    {
        var (teamId, roleId) = await SeedAsync();
        var mine = await AddAsync(new ScopedUserRole { UserId = Person, UserRoleId = roleId, SpaceId = 2 });
        var teams = await AddAsync(new ScopedUserRole { TeamId = teamId, UserRoleId = roleId, SpaceId = 1 });

        var locations = await Run<IResourceScopeResolverRegistry, IReadOnlyList<LocatedResource>>(r => r.Get(ResourceKind.ScopedUserRole).LocateAsync([mine], CancellationToken.None));
        locations.ShouldHaveSingleItem().SpaceId.ShouldBe(2);

        await Run<IScopedUserRoleDataProvider>(async p => { await p.DeleteAsync(mine); await p.DeleteAsync(teams); });

        (await Run<SquidDbContext, List<int>>(db => db.Set<ScopedUserRole>().Select(r => r.Id).ToListAsync())).ShouldBe([mine]);
    }

    [Fact]
    public async Task RemovingARoleFromATeam_FindsNoRoleOfAPerson_AndStillAcceptsAnIdThatIsGone()
    {
        var (teamId, roleId) = await SeedAsync();
        var mine = await AddAsync(new ScopedUserRole { UserId = Person, UserRoleId = roleId, SpaceId = 1 });
        var teams = await AddAsync(new ScopedUserRole { TeamId = teamId, UserRoleId = roleId, SpaceId = 1 });

        (await Should.ThrowAsync<ScopedUserRoleNotFoundException>(() => Run<IUserRoleService>(s => s.RemoveRoleFromTeamAsync(mine)))).ScopedUserRoleId.ShouldBe(mine);
        await Run<IUserRoleService>(s => s.RemoveRoleFromTeamAsync(teams));
        await Run<IUserRoleService>(s => s.RemoveRoleFromTeamAsync(teams));

        (await Run<SquidDbContext, List<int>>(db => db.Set<ScopedUserRole>().Select(r => r.Id).ToListAsync())).ShouldBe([mine]);
    }

    [Fact]
    public async Task DeletingAPerson_TakesTheirRolesAway()
    {
        var (_, roleId) = await SeedAsync();
        await AddAsync(new ScopedUserRole { UserId = Person, UserRoleId = roleId, SpaceId = 1 });

        await Run<SquidDbContext>(db => db.Set<UserAccount>().Where(u => u.Id == Person).ExecuteDeleteAsync());

        (await Run<SquidDbContext, int>(db => db.Set<ScopedUserRole>().CountAsync())).ShouldBe(0);
    }

    private async Task<(int TeamId, int RoleId)> SeedAsync()
    {
        var team = new Team { Name = "team", SpaceId = 1 };
        var role = new UserRole { Name = "role", IsBuiltIn = false };

        await Run<ITeamDataProvider, IUserRoleDataProvider, SquidDbContext>(async (teams, roles, db) =>
        {
            await teams.AddAsync(team);
            await roles.AddAsync(role);
            db.AddRange(new[] { Person, Person + 1 }.Select(id => new UserAccount { Id = id, UserName = $"user-{id}", NormalizedUserName = $"USER-{id}", DisplayName = "User", PasswordHash = "unused" }));
            await db.SaveChangesAsync();
        });

        return (team.Id, role.Id);
    }

    private async Task<int> AddAsync(ScopedUserRole role)
    {
        await Run<IScopedUserRoleDataProvider>(p => p.AddAsync(role));

        return role.Id;
    }
}
