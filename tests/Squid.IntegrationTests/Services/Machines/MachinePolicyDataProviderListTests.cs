using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Machines;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// The machine policy list queries against real Postgres: the legacy list query's SQL, captured from the unmodified data provider on main
/// and pinned here, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class MachinePolicyDataProviderListTests : TestBase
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
}
