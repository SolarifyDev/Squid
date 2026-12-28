using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// The legacy list queries of users, user roles, teams, team members, team role assignments and spaces against real Postgres: the SQL each
/// sends, captured from the unmodified code on main and pinned here, so the canonical pages built beside them can never change what a
/// legacy list sends. None of these resources is narrowed by role scope, so there is no scoped variant to pin.
/// </summary>
public class IdentityLegacyListSqlTests : IntegrationTestBase<IdentityLegacyListSqlTests>
{
    public IdentityLegacyListSqlTests() : base("IdentityLegacyListSql", "squid_it_identity_legacy_list_sql")
    {
    }

    [Fact]
    public async Task LegacyUserList_SendsExactlyTheSqlMainSent()
    {
        var sql = await CaptureAsync<IAccountService>(service => service.GetAllAsync());

        sql.ShouldBe("""
            SELECT u.id, u.created_by, u.created_date, u.display_name, u.is_disabled, u.is_service, u.is_system, u.last_modified_by, u.last_modified_date, u.must_change_password, u.normalized_user_name, u.password_hash, u.sign_in_version, u.user_name
            FROM user_account AS u
            WHERE NOT (u.is_system)
            """);
    }

    [Fact]
    public async Task LegacyUserRoleList_SendsExactlyTheSqlMainSent()
    {
        var sql = await CaptureAsync<IUserRoleDataProvider>(provider => provider.GetAllAsync());

        sql.ShouldBe("""
            SELECT u.id, u.created_by, u.created_date, u.description, u.is_built_in, u.last_modified_by, u.last_modified_date, u.name
            FROM user_role AS u
            """);
    }

    [Fact]
    public async Task LegacyTeamList_SendsExactlyTheSqlMainSent()
    {
        var sql = await CaptureAsync<ITeamDataProvider>(provider => provider.GetAllBySpaceAsync(1));

        sql.ShouldBe("""
            SELECT t.id, t.created_by, t.created_date, t.description, t.is_built_in, t.last_modified_by, t.last_modified_date, t.name, t.space_id
            FROM team AS t
            WHERE t.space_id = @__spaceId_0 OR t.space_id = 0
            """);
    }

    [Fact]
    public async Task LegacyTeamMemberList_SendsExactlyTheSqlMainSent()
    {
        var sql = await CaptureAsync<ITeamService>(service => service.GetMembersAsync(7));

        sql.ShouldBe("""
            SELECT t.team_id AS "TeamId", t.user_id AS "UserId", u.user_name AS "UserName", u.display_name AS "DisplayName"
            FROM team_member AS t
            INNER JOIN user_account AS u ON t.user_id = u.id
            WHERE t.team_id = @__teamId_0
            """);
    }

    [Fact]
    public async Task LegacyTeamRoleAssignmentList_SendsExactlyTheSqlMainSent()
    {
        var sql = await CaptureAsync<IScopedUserRoleDataProvider>(provider => provider.GetByTeamIdsAsync([7]));

        sql.ShouldBe("""
            SELECT s.id, s.created_by, s.created_date, s.last_modified_by, s.last_modified_date, s.limited_to_projects, s.space_id, s.team_id, s.user_id, s.user_role_id
            FROM scoped_user_role AS s
            WHERE s.team_id IS NOT NULL AND s.team_id = ANY (@__teamIds_0)
            """);
    }

    [Fact]
    public async Task LegacySpaceList_SendsExactlyTheSqlMainSent()
    {
        var sql = await CaptureAsync<ISpaceDataProvider>(provider => provider.GetAllAsync());

        sql.ShouldBe("""
            SELECT s.id, s.app_run_retention_policy, s.created_by, s.created_date, s.default_runbook_run_retention_policy, s.description, s.is_default, s.is_private, s.json, s.last_modified_by, s.last_modified_date, s.name, s.owner_team_id, s.slug, s.task_queue_stopped
            FROM space AS s
            """);
    }

    private async Task<string> CaptureAsync<T>(Func<T, Task> query)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run(query, builder => { capture.Registration(connectionString)(builder); AccountServiceFakes.Register(builder); });

        return string.Join("\n---\n", capture.Commands);
    }
}
