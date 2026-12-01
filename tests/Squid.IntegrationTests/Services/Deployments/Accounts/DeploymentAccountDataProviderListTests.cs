using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Account;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Deployments.Accounts;

/// <summary>
/// The account list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and
/// pinned here, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class DeploymentAccountDataProviderListTests : TestBase
{
    private const string LegacySql =
        """
        SELECT count(*)::int
        FROM deployment_account AS d
        WHERE d.space_id = @__spaceId_Value_0
        ---
        SELECT d.id, d.account_type, d.created_by, d.created_date, d.credentials, d.description, d.environment_ids, d.last_modified_by, d.last_modified_date, d.name, d.slug, d.space_id
        FROM deployment_account AS d
        WHERE d.space_id = @__spaceId_Value_0
        LIMIT @__p_2 OFFSET @__p_1
        """;

    public DeploymentAccountDataProviderListTests() : base("DeploymentAccountDataProviderList", "squid_it_account_list")
    {
    }

    [Fact]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent()
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IDeploymentAccountDataProvider>(provider => provider.GetAccountPagingAsync(1, 3, 10), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(LegacySql);
    }
}
