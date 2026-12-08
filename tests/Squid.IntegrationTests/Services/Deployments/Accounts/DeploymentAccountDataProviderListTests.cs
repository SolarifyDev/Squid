using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Deployments.Accounts;

/// <summary>
/// The account list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and
/// pinned here, so a canonical list built beside it can never change what the legacy list sends; and the canonical page: one space, name
/// then id, the space's total, credentials decrypted for the summary exactly as the legacy list loads them.
/// </summary>
public class DeploymentAccountDataProviderListTests : IntegrationTestBase<DeploymentAccountDataProviderListTests>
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

    [Theory]
    [InlineData(1, 0, 30, new[] { 1, 2, 0 }, 3)]
    [InlineData(1, 1, 1, new[] { 2 }, 3)]
    [InlineData(2, 0, 30, new[] { 3 }, 1)]
    [InlineData(3, 0, 30, new int[0], 0)]
    public async Task SpacePage_ReturnsOnlyTheSpacesAccounts_InNameThenIdOrder_AndCountsThemAll(int spaceId, int skip, int take, int[] expectedSeedIndexes, int expectedTotal)
    {
        var ids = await SeedAsync(("b", 1), ("a", 1), ("a", 1), ("other-space", 2));

        var page = await Run<IDeploymentAccountDataProvider, PagedResult<DeploymentAccount>>(provider => provider.GetAccountPageAsync(spaceId, skip, take));

        page.Items.Select(a => a.Id).ShouldBe(expectedSeedIndexes.Select(i => ids[i]));
        page.TotalCount.ShouldBe(expectedTotal);
    }

    [Fact]
    public async Task SpacePage_LoadsCredentialsDecrypted_AsTheLegacyListDoes()
    {
        await SeedAsync(("a", 1));

        var page = await Run<IDeploymentAccountDataProvider, PagedResult<DeploymentAccount>>(provider => provider.GetAccountPageAsync(1, 0, 30));
        var (_, legacy) = await Run<IDeploymentAccountDataProvider, (int, List<DeploymentAccount>)>(provider => provider.GetAccountPagingAsync(1, 1, 30));

        page.Items.Single().Credentials.ShouldBe(Credentials);
        page.Items.Single().Credentials.ShouldBe(legacy.Single().Credentials);
    }

    private const string Credentials = """{"Username":"user","Password":"secret"}""";

    private async Task<List<int>> SeedAsync(params (string Name, int SpaceId)[] accounts)
    {
        var ids = new List<int>();

        await Run<IDeploymentAccountDataProvider>(async provider =>
        {
            foreach (var (name, spaceId) in accounts)
            {
                var account = await provider.AddAccountAsync(new DeploymentAccount { Name = name, Slug = $"account-{Guid.NewGuid():N}", SpaceId = spaceId, AccountType = AccountType.UsernamePassword, Credentials = Credentials }).ConfigureAwait(false);

                ids.Add(account.Id);
            }
        }).ConfigureAwait(false);

        return ids;
    }
}
