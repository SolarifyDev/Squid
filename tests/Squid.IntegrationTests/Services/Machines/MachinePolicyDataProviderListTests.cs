using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Machines;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// The machine policy list queries against real Postgres: the legacy list query's SQL, captured from the unmodified data provider on main
/// and pinned here, so a canonical list built beside it can never change what the legacy list sends when no space is named; and the
/// canonical page, which lists exactly the legacy list's policies (every space's when no space is named, one space's when one is), name then
/// id, with paging.
/// </summary>
public class MachinePolicyDataProviderListTests : IntegrationTestBase<MachinePolicyDataProviderListTests>
{
    private const string LegacySql =
        """
        SELECT m.id, m.connection_connect_timeout, m.connection_retry_count_limit, m.connection_retry_sleep_interval, m.connection_retry_time_limit, m.created_by, m.created_date, m.description, m.is_default, m.last_modified_by, m.last_modified_date, m.machine_cleanup_policy, m.machine_connectivity_policy, m.machine_health_check_policy, m.machine_rpc_call_retry_policy, m.machine_update_policy, m.name, m.polling_request_queue_timeout, m.space_id
        FROM machine_policy AS m
        """;

    public MachinePolicyDataProviderListTests() : base("MachinePolicyDataProviderList", "squid_it_machine_policy_list")
    {
    }

    [Fact]
    public async Task LegacyListQuery_SendsExactlyTheSqlMainSent()
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IMachinePolicyDataProvider>(provider => provider.GetAllAsync(), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(LegacySql);
    }

    [Fact]
    public async Task Page_ListsExactlyTheLegacyListsPolicies_EverySpaces_InNameThenIdOrder()
    {
        var ids = await SeedAsync(("policy-b", 1), ("policy-a", 2), ("policy-a", 3));

        var legacy = await Run<IMachinePolicyDataProvider, List<MachinePolicy>>(provider => provider.GetAllAsync());
        var page = await Run<IMachinePolicyDataProvider, PagedResult<MachinePolicy>>(provider => provider.GetPageAsync(null, 0, 500));

        page.Items.Select(p => p.Id).ShouldBe(legacy.Select(p => p.Id), ignoreOrder: true);
        page.TotalCount.ShouldBe(legacy.Count);
        page.Items.Select(p => p.Id).Where(ids.Contains).ShouldBe([ids[1], ids[2], ids[0]]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Page_OfASpace_ListsExactlyTheLegacyListsPoliciesOfThatSpace(int spaceId)
    {
        await SeedAsync(("policy-b", 1), ("policy-a", 2), ("policy-c", 1));

        var legacy = await Run<IMachinePolicyDataProvider, List<MachinePolicy>>(provider => provider.GetBySpaceAsync(spaceId));
        var page = await Run<IMachinePolicyDataProvider, PagedResult<MachinePolicy>>(provider => provider.GetPageAsync(spaceId, 0, 500));

        legacy.ShouldAllBe(p => p.SpaceId == spaceId);
        page.Items.Select(p => p.Id).ShouldBe(legacy.Select(p => p.Id), ignoreOrder: true);
        page.TotalCount.ShouldBe(legacy.Count);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    public async Task Page_SkipsAndTakesWithinTheFullOrder_AndAlwaysCountsEveryPolicy(int skip, int take)
    {
        await SeedAsync(("policy-b", 1), ("policy-a", 2), ("policy-c", 3));

        var full = await Run<IMachinePolicyDataProvider, PagedResult<MachinePolicy>>(provider => provider.GetPageAsync(null, 0, 500));
        var page = await Run<IMachinePolicyDataProvider, PagedResult<MachinePolicy>>(provider => provider.GetPageAsync(null, skip, take));

        page.Items.Select(p => p.Id).ShouldBe(full.Items.Skip(skip).Take(take).Select(p => p.Id));
        page.TotalCount.ShouldBe(full.TotalCount);
    }

    private async Task<List<int>> SeedAsync(params (string Name, int SpaceId)[] policies)
    {
        var ids = new List<int>();

        await Run<IMachinePolicyDataProvider>(async provider =>
        {
            foreach (var (name, spaceId) in policies)
            {
                var policy = new MachinePolicy { Name = name, SpaceId = spaceId };

                await provider.AddAsync(policy).ConfigureAwait(false);
                ids.Add(policy.Id);
            }
        }).ConfigureAwait(false);

        return ids;
    }
}
