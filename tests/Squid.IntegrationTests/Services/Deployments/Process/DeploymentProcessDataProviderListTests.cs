using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Process;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.Process;

/// <summary>
/// The deployment process list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on
/// main and pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class DeploymentProcessDataProviderListTests : IntegrationTestBase<DeploymentProcessDataProviderListTests>
{
    public DeploymentProcessDataProviderListTests() : base("DeploymentProcessDataProviderList", "squid_it_process_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM deployment_process AS d
            WHERE d.space_id = @__spaceId_Value_0 AND d.project_id = @__projectId_Value_1
            ---
            SELECT d0.id, d0.created_by, d0.created_date, d0.last_modified_by, d0.last_modified_date, d0.project_id, d0.space_id, d0.version
            FROM (
                SELECT d.id, d.created_by, d.created_date, d.last_modified_by, d.last_modified_date, d.project_id, d.space_id, d.version
                FROM deployment_process AS d
                WHERE d.space_id = @__spaceId_Value_0 AND d.project_id = @__projectId_Value_1
                LIMIT @__p_2 OFFSET @__p_2
            ) AS d0
            ORDER BY d0.version DESC, d0.last_modified_date DESC
            """
        },
        {
            true,
            """
            -- resource-scope-visibility

            SELECT p.id AS "Id", p.project_group_id AS "ProjectGroupId"
            FROM project AS p
            WHERE p.id = ANY (@__projectIds_0) OR p.project_group_id = ANY (@__groupIds_1)
            ---
            SELECT count(*)::int
            FROM deployment_process AS d
            WHERE d.space_id = @__spaceId_Value_0 AND d.project_id = @__projectId_Value_1 AND (d.project_id <= 0 OR d.project_id = 301)
            ---
            SELECT d0.id, d0.created_by, d0.created_date, d0.last_modified_by, d0.last_modified_date, d0.project_id, d0.space_id, d0.version
            FROM (
                SELECT d.id, d.created_by, d.created_date, d.last_modified_by, d.last_modified_date, d.project_id, d.space_id, d.version
                FROM deployment_process AS d
                WHERE d.space_id = @__spaceId_Value_0 AND d.project_id = @__projectId_Value_1 AND (d.project_id <= 0 OR d.project_id = 301)
                LIMIT @__p_2 OFFSET @__p_2
            ) AS d0
            ORDER BY d0.version DESC, d0.last_modified_date DESC
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.ProcessView, new RoleScopeGrant(new HashSet<int> { 301 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IDeploymentProcessDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetDeploymentProcessPagingAsync(1, 7, 2, 10)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }

    [Theory]
    [InlineData(1, null, 0, 30, false, new[] { 12, 11, 13 }, 3)]
    [InlineData(1, null, 1, 1, false, new[] { 11 }, 3)]
    [InlineData(1, 11, 0, 30, false, new[] { 11 }, 1)]
    [InlineData(2, null, 0, 30, false, new[] { 14 }, 1)]
    [InlineData(3, null, 0, 30, false, new int[0], 0)]
    [InlineData(1, null, 0, 30, true, new[] { 11 }, 1)]
    public async Task CanonicalPage_IsTheSpacesProcesses_FilteredByProjectAndRoleScope_NewestVersionFirst_AndCountedWholly(int spaceId, int? projectId, int skip, int take, bool scopedToProject11, int[] expectedProjects, int expectedTotal)
    {
        await SeedAsync((11, 1, 2), (12, 1, 3), (13, 1, 1), (14, 2, 1));
        var frame = scopedToProject11 ? SqlCapture.Restricted(Permission.ProcessView, new RoleScopeGrant(new HashSet<int> { 11 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IDeploymentProcessDataProvider, IResourceScopeContext>(async (provider, context) =>
        {
            var page = await SqlCapture.InFrameAsync(context, frame, () => provider.GetDeploymentProcessPageAsync(spaceId, projectId, skip, take)).ConfigureAwait(false);

            page.Items.Select(p => p.ProjectId).ShouldBe(expectedProjects);
            page.TotalCount.ShouldBe(expectedTotal);
        });
    }

    private async Task SeedAsync(params (int ProjectId, int SpaceId, int Version)[] processes)
    {
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var (projectId, spaceId, version) in processes)
            {
                await repository.InsertAsync(new DeploymentProcess { ProjectId = projectId, SpaceId = spaceId, Version = version }).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
            }
        });
    }
}
