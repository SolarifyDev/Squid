using Squid.Core.Services.Deployments.ExternalFeeds.PackageSearch;
using Squid.Message.Constants;
using Squid.Message.Requests.Deployments.ExternalFeed;

namespace Squid.Core.Services.Deployments.ExternalFeeds;

public interface IExternalFeedPackageSearchService : IScopedDependency
{
    Task<SearchFeedPackagesResponseData> SearchAsync(int feedId, string query, int take, CancellationToken ct);
}

public class ExternalFeedPackageSearchService(
    IExternalFeedDataProvider dataProvider,
    IEnumerable<IPackageSearchStrategy> strategies) : IExternalFeedPackageSearchService
{
    public async Task<SearchFeedPackagesResponseData> SearchAsync(int feedId, string query, int take, CancellationToken ct)
    {
        var feed = await dataProvider.GetFeedByIdAsync(feedId, ct).ConfigureAwait(false);

        if (feed == null)
            return new SearchFeedPackagesResponseData { Packages = [] };

        // The built-in feed lives in Squid itself and has no URI.
        if (string.IsNullOrWhiteSpace(feed.FeedUri) && !BuiltInFeed.IsBuiltIn(feed.FeedType))
            return new SearchFeedPackagesResponseData { Packages = [] };

        var strategy = strategies.FirstOrDefault(s => s.CanHandle(feed.FeedType));

        if (strategy == null)
            return new SearchFeedPackagesResponseData { Packages = [] };

        var packages = await ExternalFeedReading.ReadAsync(feed, () => strategy.SearchAsync(feed, query, take, ct), ct).ConfigureAwait(false);

        return new SearchFeedPackagesResponseData { Packages = packages };
    }
}
