using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.PackageStorage;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Requests.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// The canonical built-in package pages against real Postgres: the package page is the legacy list's own query (one feed per space, ordered
/// by package id) and the version page is cut from the legacy version list's order (by version precedence, which only the parsed versions
/// know). Both are counted over the whole package or feed and see only the request space's feed. Packages are space-level: no role scope
/// narrows them.
/// </summary>
public class BuiltInPackageListIntegrationTests : IntegrationTestBase<BuiltInPackageListIntegrationTests>
{
    public BuiltInPackageListIntegrationTests() : base("BuiltInPackageList", "squid_it_builtin_package_list")
    {
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 1)]
    public async Task PackagePage_IsTheLegacyListPage_AndSeesOnlyTheRequestSpace(int skip, int take)
    {
        var spaceId = await SeedAsync(("Zeta.App", "1.0.0"), ("Alpha.App", "1.0.0"), ("Alpha.App", "2.0.0"), ("Mid.App", "1.0.0"));

        await SeedAsync(("Foreign.App", "1.0.0"));

        var legacy = await Run<IBuiltInPackageQueryService, ListBuiltInPackagesResponseData>(query => query.ListPackagesAsync(new ListBuiltInPackagesRequest { SpaceId = spaceId, Skip = skip, Take = take }, CancellationToken.None));
        var page = await Run<IBuiltInPackageQueryService, PagedResult<BuiltInPackageDto>>(query => query.ListPackagePageAsync(new BuiltInPackageListRequest { SpaceId = spaceId, Skip = skip, Take = take }, CancellationToken.None));

        page.TotalCount.ShouldBe(3);
        page.Items.Select(p => (p.PackageId, p.VersionCount, p.HighestVersion)).ShouldBe(legacy.Packages.Select(p => (p.PackageId, p.VersionCount, p.HighestVersion)));
        page.Items.Select(p => p.PackageId).ShouldBe(new[] { "Alpha.App", "Mid.App", "Zeta.App" }.Skip(skip).Take(take));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(3, 1)]
    public async Task VersionPage_IsCutFromTheLegacyVersionOrder_AndCountsEveryVersion(int skip, int take)
    {
        var spaceId = await SeedAsync(("Acme.Web", "1.0.0"), ("Acme.Web", "1.10.0"), ("Acme.Web", "2.0.0-rc.1"), ("Acme.Web", "1.2.3-beta.1+build.5"));

        var legacy = await Run<IBuiltInPackageQueryService, ListBuiltInPackageVersionsResponseData>(query => query.ListVersionsAsync(new ListBuiltInPackageVersionsRequest { SpaceId = spaceId, PackageId = "Acme.Web" }, CancellationToken.None));
        var page = await Run<IBuiltInPackageQueryService, PagedResult<BuiltInPackageVersionDto>>(query => query.ListVersionPageAsync(new BuiltInPackageVersionListRequest { SpaceId = spaceId, PackageId = "Acme.Web", Skip = skip, Take = take }, CancellationToken.None));

        page.TotalCount.ShouldBe(4);
        page.Items.Select(v => v.Version).ShouldBe(legacy.Versions.Skip(skip).Take(take).Select(v => v.Version));
        legacy.Versions.Select(v => v.Version).ShouldBe(["2.0.0-rc.1", "1.10.0", "1.2.3-beta.1+build.5", "1.0.0"]);
    }

    [Fact]
    public async Task VersionPage_OfAPackageOnlyAnotherSpaceHas_IsNotFound()
    {
        var mine = await SeedAsync(("Mine.App", "1.0.0"));

        await SeedAsync(("Theirs.App", "1.0.0"));

        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => Run<IBuiltInPackageQueryService, PagedResult<BuiltInPackageVersionDto>>(query => query.ListVersionPageAsync(new BuiltInPackageVersionListRequest { SpaceId = mine, PackageId = "Theirs.App" }, CancellationToken.None)));
    }

    // A new space with its built-in feed and the given versions in it; returns the space id.
    private async Task<int> SeedAsync(params (string PackageId, string Version)[] versions)
    {
        var spaceId = await SpaceAsync();

        await Run<IBuiltInFeedProvisioner>(provisioner => provisioner.EnsureAsync(spaceId, CancellationToken.None));

        var feedId = (await Run<IBuiltInFeedLocator, ExternalFeed>(locator => locator.GetAsync(spaceId, CancellationToken.None))).Id;
        var storeId = await StoreIdAsync();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var (packageId, version) in versions) await repository.InsertAsync(Row(spaceId, feedId, storeId, packageId, version));

            await unitOfWork.SaveChangesAsync();
        });

        return spaceId;
    }

    private async Task<int> SpaceAsync()
    {
        var slug = $"list{Guid.NewGuid():N}"[..12];
        var space = new Space { Name = slug, Slug = slug, Json = "{}" };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(space);
            await unitOfWork.SaveChangesAsync();
        });

        return space.Id;
    }

    private async Task<int> StoreIdAsync()
    {
        var store = new PackageStore { Name = $"list-{Guid.NewGuid():N}", Kind = "FileSystem" };

        await Run<IPackageStoreDataProvider>(provider => provider.AddAsync(store, CancellationToken.None));

        return store.Id;
    }

    private static BuiltInPackage Row(int spaceId, int feedId, int storeId, string packageId, string version)
    {
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(packageId + version))).ToLowerInvariant();

        return new BuiltInPackage { SpaceId = spaceId, FeedId = feedId, StoreId = storeId, PackageId = packageId, Version = version, FileExtension = ".zip", SizeBytes = 10, Sha256 = sha, ContentFingerprint = sha, BlobKey = $"{packageId}/{version}.zip", Source = "api" };
    }
}
