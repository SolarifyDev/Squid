using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.PackageStorage;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>What a space's built-in repository holds and where it keeps it.</summary>
public interface IBuiltInRepositorySummaryService : IScopedDependency
{
    Task<GetBuiltInRepositorySummaryResponseData> GetAsync(int spaceId, CancellationToken ct);
}

public sealed class BuiltInRepositorySummaryService(IBuiltInFeedLocator feeds, IBuiltInPackageBrowser browser, IPackageStoreService stores) : IBuiltInRepositorySummaryService
{
    public async Task<GetBuiltInRepositorySummaryResponseData> GetAsync(int spaceId, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(spaceId, ct).ConfigureAwait(false);
        var totals = await browser.GetTotalsAsync(feed.Id, ct).ConfigureAwait(false);
        var data = new GetBuiltInRepositorySummaryResponseData { FeedId = feed.Id, PackageCount = totals.PackageCount, VersionCount = totals.VersionCount, TotalSizeBytes = totals.TotalSizeBytes };

        await FillStoreAsync(data, feed, ct).ConfigureAwait(false);

        return data;
    }

    // The store pushes go to: the feed's own, or the default one. A store that cannot be found is reported as a warning rather than failing the page.
    private async Task FillStoreAsync(GetBuiltInRepositorySummaryResponseData data, ExternalFeed feed, CancellationToken ct)
    {
        var configured = ExternalFeedProperties.GetString(feed, BuiltInFeed.StoreIdProperty);

        if (string.IsNullOrWhiteSpace(configured))
        {
            Apply(data, (await stores.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(s => s.IsDefault));

            return;
        }

        if (!int.TryParse(configured, out var storeId))
        {
            data.StoreWarnings.Add($"The feed's StoreId '{configured}' is not a package store id.");

            return;
        }

        await ApplyConfiguredAsync(data, storeId, ct).ConfigureAwait(false);
    }

    private async Task ApplyConfiguredAsync(GetBuiltInRepositorySummaryResponseData data, int storeId, CancellationToken ct)
    {
        try
        {
            Apply(data, await stores.GetAsync(storeId, ct).ConfigureAwait(false));
        }
        catch (PackageStoreNotFoundException)
        {
            data.StoreId = storeId;
            data.StoreWarnings.Add($"The package store {storeId} the feed points at no longer exists.");
        }
    }

    private static void Apply(GetBuiltInRepositorySummaryResponseData data, PackageStoreDto store)
    {
        if (store == null) return;

        data.StoreId = store.Id;
        data.StoreName = store.Name;
        data.StoreLocation = store.Location;
        data.StoreWarnings.AddRange(store.Warnings);
    }
}
