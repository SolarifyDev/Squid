using Microsoft.EntityFrameworkCore;
using Squid.IntegrationTests.Base;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// The first test of a class sees the same empty database as every later one. The migrations and the startup seeders write rows (the internal user
/// 8888 among them) that <see cref="TestBase"/> only truncates after a test, so a test that inserted such a row itself failed with a duplicate key
/// whenever it happened to run first (ApiKeyIntegrationTests on CI). This class has a single test, so it is always the first one.
/// </summary>
public class FirstTestSeesAnEmptyDatabaseTests : IntegrationTestBase<FirstTestSeesAnEmptyDatabaseTests>
{
    public FirstTestSeesAnEmptyDatabaseTests() : base("FirstTestSeesAnEmptyDatabase", "squid_it_first_test_empty")
    {
    }

    [Fact]
    public async Task TheOnlyTestOfAClass_FindsNoSeededRows()
    {
        var users = await Run<SquidDbContext, long>(db => db.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM user_account").SingleAsync());

        users.ShouldBe(0, "the migration and InternalUserSeeder write user 8888; the database must be cleared before a class's first test as it is after every test");
    }
}
