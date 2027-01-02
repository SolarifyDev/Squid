using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Message.Constants;
using Squid.Message.Requests.Deployments.ExternalFeed;

namespace Squid.Core.Services.Deployments.ExternalFeeds;

public interface IExternalFeedPackageVersionService : IScopedDependency
{
    Task<SearchFeedPackageVersionsResponseData> ListVersionsAsync(int feedId, string packageId, int take, bool includePreRelease, string filter, CancellationToken ct);

    /// <summary>
    /// Every version the feed holds for <paramref name="packageId"/>, highest first, and why the listing did not complete when it did not (a
    /// missing feed, an unsupported feed type, an HTTP error, a page that failed after others were read): for manual release resolution.
    /// Network exceptions propagate.
    /// </summary>
    Task<FeedVersionListing> ReadAllVersionsAsync(int feedId, string packageId, CancellationToken ct);

    /// <summary>
    /// Strict completeness variant of <see cref="ReadAllVersionsAsync"/> for automated triggers: also fails when enumeration is truncated by a
    /// cap or size limit, or when an upstream response is structurally unreadable.
    /// </summary>
    Task<FeedVersionListing> ReadCompleteVersionsAsync(int feedId, string packageId, CancellationToken ct);
}

public class ExternalFeedPackageVersionService(
    IExternalFeedDataProvider dataProvider,
    IEnumerable<IPackageVersionStrategy> strategies) : IExternalFeedPackageVersionService
{
    public async Task<SearchFeedPackageVersionsResponseData> ListVersionsAsync(int feedId, string packageId, int take, bool includePreRelease, string filter, CancellationToken ct)
    {
        var feed = await dataProvider.GetFeedByIdAsync(feedId, ct).ConfigureAwait(false);

        // The built-in feed lives in Squid itself and has no URI.
        if (feed == null || (string.IsNullOrWhiteSpace(feed.FeedUri) && !BuiltInFeed.IsBuiltIn(feed.FeedType)))
            return new SearchFeedPackageVersionsResponseData { Versions = [] };

        var strategy = strategies.FirstOrDefault(s => s.CanHandle(feed.FeedType));

        if (strategy == null)
            return new SearchFeedPackageVersionsResponseData { Versions = [] };

        // Strategy returns ALL upstream versions (paginated, capped at the
        // enumeration sanity limit). PackageVersionFilter is the SINGLE point of
        // filter + semver sort + take, so a newly-pushed version that's lex-late
        // upstream (e.g. 1.1.0 when 1.0.3-8 lex-sorts before it) still surfaces
        // in the dropdown. See IPackageVersionStrategy doc for why take was
        // removed from the strategy contract.
        var versions = await ExternalFeedReading.ReadAsync(feed, () => strategy.ListVersionsAsync(feed, packageId, ct), ct).ConfigureAwait(false);

        versions = PackageVersionFilter.Apply(versions, includePreRelease, filter, take);

        return new SearchFeedPackageVersionsResponseData { Versions = versions };
    }

    public Task<FeedVersionListing> ReadAllVersionsAsync(int feedId, string packageId, CancellationToken ct) =>
        ReadVersionsCoreAsync(feedId, packageId, strict: false, ct);

    public Task<FeedVersionListing> ReadCompleteVersionsAsync(int feedId, string packageId, CancellationToken ct) =>
        ReadVersionsCoreAsync(feedId, packageId, strict: true, ct);

    private async Task<FeedVersionListing> ReadVersionsCoreAsync(int feedId, string packageId, bool strict, CancellationToken ct)
    {
        var feed = await dataProvider.GetFeedByIdAsync(feedId, ct).ConfigureAwait(false);

        if (feed == null) return FeedVersionListing.Failed([], $"feed {feedId} does not exist");

        var strategy = strategies.FirstOrDefault(s => s.CanHandle(feed.FeedType));

        if (strategy == null) return FeedVersionListing.Failed([], $"Squid cannot list the versions of a {feed.FeedType} feed");

        var listing = strict
            ? await strategy.ReadCompleteVersionsAsync(feed, packageId, ct).ConfigureAwait(false)
            : await strategy.ReadVersionsAsync(feed, packageId, ct).ConfigureAwait(false);

        return listing with { Versions = PackageVersionFilter.SortByVersionDescending(listing.Versions) };
    }
}
