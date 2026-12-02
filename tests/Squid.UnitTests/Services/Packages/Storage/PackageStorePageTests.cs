using System.Linq;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Packages.Storage.Providers.FileSystem;
using Squid.Core.Settings.Setup;
using Squid.Message.Requests.PackageStorage;
using Squid.UnitTests.Services.Packages.Storage.Support;

namespace Squid.UnitTests.Services.Packages.Storage;

/// <summary>The canonical pages of stores and providers hold exactly the items the legacy lists hold at those positions, and count them all.</summary>
public sealed class PackageStorePageTests
{
    private readonly FakePackageStoreDataProvider _table = new();
    private readonly PackageStoreService _service;

    public PackageStorePageTests()
    {
        _service = new PackageStoreService(_table, [new FakeSecretBlobStoreProvider(), new FileSystemPackageBlobStoreProvider(new DataDirectorySetting(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()))], []);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 1)]
    public async Task StorePage_IsTheListCut_AndCountsEveryStore(int skip, int take)
    {
        foreach (var name in new[] { "Charlie", "Alpha", "Bravo" }) _table.Seed(name, FileSystemPackageBlobStore.StoreKind);

        var all = await _service.ListAsync(CancellationToken.None);
        var page = await _service.ListPageAsync(new PackageStoreListRequest { Skip = skip, Take = take }, CancellationToken.None);

        page.TotalCount.ShouldBe(3);
        page.Items.Select(s => s.Name).ShouldBe(all.OrderBy(s => s.Name, StringComparer.Ordinal).Skip(skip).Take(take).Select(s => s.Name));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    public void ProviderPage_IsTheDescribedProvidersCut_AndCountsThemAll(int skip, int take)
    {
        var all = _service.DescribeProviders();

        var page = _service.DescribeProviderPage(new PackageStoreProviderListRequest { Skip = skip, Take = take });

        page.TotalCount.ShouldBe(all.Count);
        page.Items.Select(p => p.Kind).ShouldBe(all.Skip(skip).Take(take).Select(p => p.Kind));
    }
}
