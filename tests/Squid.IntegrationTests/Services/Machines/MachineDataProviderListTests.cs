using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Machines;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Requests.Machines;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// The machine list queries against real Postgres: the legacy per-space paging query's SQL, captured from the unmodified data provider on
/// main and pinned here, so a canonical list built beside it can never change what the legacy list sends; the canonical page (one space,
/// by name, unique in a space, then id; the space's total) at the data provider; and the canonical list at the service, where a scoped caller's page is cut from
/// the machines its role scope lets it see, as the legacy list does.
/// </summary>
public class MachineDataProviderListTests : IntegrationTestBase<MachineDataProviderListTests>
{
    private const string LegacySql =
        """
        SELECT count(*)::int
        FROM machine AS m
        WHERE m.space_id = @__spaceId_0
        ---
        SELECT m.id, m.created_by, m.created_date, m.endpoint, m.environment_ids, m.health_detail, m.health_last_checked, m.health_status, m.is_disabled, m.last_modified_by, m.last_modified_date, m.last_upgrade_trace_json, m.last_upgrade_trace_updated_at, m.machine_policy_id, m.name, m.roles, m.runtime_capabilities_json, m.runtime_capabilities_updated_at, m.slug, m.space_id, m.unavailable_since
        FROM machine AS m
        WHERE m.space_id = @__spaceId_0
        LIMIT @__p_2 OFFSET @__p_1
        """;

    public MachineDataProviderListTests() : base("MachineDataProviderList", "squid_it_machine_list")
    {
    }

    [Fact]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent()
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IMachineDataProvider>(provider => provider.GetMachinesInSpacePagingAsync(1, 3, 10), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(LegacySql);
    }

    [Theory]
    [InlineData(1, 0, 30, new[] { 1, 0, 2 }, 3)]
    [InlineData(1, 1, 1, new[] { 0 }, 3)]
    [InlineData(2, 0, 30, new[] { 3 }, 1)]
    [InlineData(3, 0, 30, new int[0], 0)]
    public async Task SpacePage_ReturnsOnlyTheSpacesMachines_InNameOrder_AndCountsThemAll(int spaceId, int skip, int take, int[] expectedSeedIndexes, int expectedTotal)
    {
        var ids = await SeedAsync(("b", 1, 301), ("a", 1, 301), ("c", 1, 302), ("other-space", 2, 301));

        var page = await Run<IMachineDataProvider, PagedResult<Machine>>(provider => provider.GetMachinesInSpacePageAsync(spaceId, skip, take));

        page.Items.Select(m => m.Id).ShouldBe(expectedSeedIndexes.Select(i => ids[i]));
        page.TotalCount.ShouldBe(expectedTotal);
    }

    [Fact]
    public async Task SpaceInListOrder_ReturnsEveryMachineOfTheSpace_InTheOrderOfThePage()
    {
        var ids = await SeedAsync(("b", 1, 301), ("a", 1, 301), ("c", 1, 302), ("other-space", 2, 301));

        var all = await Run<IMachineDataProvider, List<Machine>>(provider => provider.GetMachinesInSpaceInListOrderAsync(1));

        all.Select(m => m.Id).ShouldBe([ids[1], ids[0], ids[2]]);
    }

    [Theory]
    [InlineData(false, 0, 30, new[] { "a-301", "a-302", "b-301" }, 3)]
    [InlineData(true, 0, 30, new[] { "a-301", "b-301" }, 2)]
    [InlineData(true, 1, 1, new[] { "b-301" }, 2)]
    public async Task ServiceList_ShowsAScopedCallerOnlyTheMachinesOfItsEnvironments_AndPagesAfterFiltering(bool scoped, int skip, int take, string[] expectedNames, int expectedTotal)
    {
        await SeedAsync(("b-301", 1, 301), ("a-301", 1, 301), ("a-302", 1, 302), ("other-space", 2, 301));

        var frame = scoped ? SqlCapture.Restricted(Permission.MachineView, new RoleScopeGrant(new HashSet<int>(), new HashSet<int>(), new HashSet<int> { 301 })) : null;
        var request = new ListMachinesRequest { SpaceId = 1, Skip = skip, Take = take };

        ListMachinesResponse response = null;

        await Run<IMachineService, IResourceScopeContext>(async (service, context) => response = await SqlCapture.InFrameAsync(context, frame, () => service.ListMachinesAsync(request, CancellationToken.None)).ConfigureAwait(false));

        response.Data.Items.Select(m => m.Name).ShouldBe(expectedNames);
        response.Data.TotalCount.ShouldBe(expectedTotal);
    }

    private async Task<List<int>> SeedAsync(params (string Name, int SpaceId, int EnvironmentId)[] machines)
    {
        var ids = new List<int>();

        await Run<IMachineDataProvider>(async provider =>
        {
            foreach (var (name, spaceId, environmentId) in machines)
            {
                var machine = new Machine { Name = name, Slug = $"{name}-{Guid.NewGuid():N}", SpaceId = spaceId, Roles = "[]", EnvironmentIds = DeploymentTargetFinder.SerializeIds([environmentId]), Endpoint = """{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub","Thumbprint":"AABB"}""" };

                await provider.AddMachineAsync(machine).ConfigureAwait(false);
                ids.Add(machine.Id);
            }
        }).ConfigureAwait(false);

        return ids;
    }
}
