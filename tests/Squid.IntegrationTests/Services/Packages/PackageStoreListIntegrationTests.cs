using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.PackageStorage;
using Squid.Core.Services.Packages.Storage;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// The package store list queries against real Postgres: the legacy query's SQL, captured from the unmodified data provider on main and
/// pinned here, and the canonical page built beside it from the same ordering — by name, then id — counted over every store. Stores are
/// system-level: no space or role scope narrows them.
/// </summary>
public class PackageStoreListIntegrationTests : IntegrationTestBase<PackageStoreListIntegrationTests>
{
    private const string LegacySql = """
        SELECT p.id, p.created_by, p.created_date, p.is_default, p.kind, p.last_modified_by, p.last_modified_date, p.last_test_message, p.last_test_succeeded, p.last_tested_date, p.name, p.properties, p.secret
        FROM package_store AS p
        ORDER BY p.name
        """;

    public PackageStoreListIntegrationTests() : base("PackageStoreList", "squid_it_package_store_list")
    {
        Run<IRepository>(repository => repository.ExecuteDeleteAsync<PackageStore>(s => s.Id > 0)).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task LegacyListQuery_SendsExactlyTheSqlMainSent()
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IPackageStoreDataProvider>(provider => provider.GetAllAsync(CancellationToken.None), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(LegacySql);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 1)]
    public async Task Page_IsTheLegacyOrderCut_AndCountsEveryStore(int skip, int take)
    {
        foreach (var name in new[] { "Charlie", "alpha", "Bravo" }) await Run<IPackageStoreDataProvider>(provider => provider.AddAsync(new PackageStore { Name = name, Kind = "FileSystem" }, CancellationToken.None));

        var all = await Run<IPackageStoreDataProvider, List<PackageStore>>(provider => provider.GetAllAsync(CancellationToken.None));
        var page = await Run<IPackageStoreDataProvider, PagedResult<PackageStore>>(provider => provider.GetPageAsync(skip, take, CancellationToken.None));

        page.TotalCount.ShouldBe(3);
        page.Items.Select(s => s.Id).ShouldBe(all.Skip(skip).Take(take).Select(s => s.Id));
    }
}
