using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Machines;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// The machine list queries against real Postgres: the legacy per-space paging query's SQL, captured from the unmodified data provider on
/// main and pinned here, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class MachineDataProviderListTests : TestBase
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
}
