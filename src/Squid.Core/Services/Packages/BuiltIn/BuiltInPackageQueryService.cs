using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Requests.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>Reads of a space's built-in feed. A space is addressed by id and the feed is found from it, so a caller cannot reach another space's feed by guessing a feed id.</summary>
public interface IBuiltInPackageQueryService : IScopedDependency
{
    Task<ListBuiltInPackagesResponseData> ListPackagesAsync(ListBuiltInPackagesRequest request, CancellationToken ct);

    Task<ListBuiltInPackageVersionsResponseData> ListVersionsAsync(ListBuiltInPackageVersionsRequest request, CancellationToken ct);

    Task<BuiltInPackageVersionDto> GetVersionAsync(GetBuiltInPackageVersionRequest request, CancellationToken ct);

    Task<PagedResult<BuiltInPackageDto>> ListPackagePageAsync(BuiltInPackageListRequest request, CancellationToken ct);

    /// <summary>Throws <c>BuiltInPackageNotFoundException</c> when the package has no versions.</summary>
    Task<PagedResult<BuiltInPackageVersionDto>> ListVersionPageAsync(BuiltInPackageVersionListRequest request, CancellationToken ct);
}

public sealed class BuiltInPackageQueryService(IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IBuiltInPackageBrowser browser) : IBuiltInPackageQueryService
{
    public async Task<ListBuiltInPackagesResponseData> ListPackagesAsync(ListBuiltInPackagesRequest request, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(request.SpaceId.GetValueOrDefault(), ct).ConfigureAwait(false);
        var take = Math.Clamp(request.Take, 1, BuiltInFeed.MaxPackagePageSize);
        var page = await browser.ListPackagesAsync(feed.Id, request.Filter, Math.Max(request.Skip, 0), take, ct).ConfigureAwait(false);

        return new ListBuiltInPackagesResponseData { FeedId = feed.Id, Packages = page.Packages, TotalCount = page.TotalCount };
    }

    public async Task<ListBuiltInPackageVersionsResponseData> ListVersionsAsync(ListBuiltInPackageVersionsRequest request, CancellationToken ct)
    {
        var versions = await ListVersionsNewestFirstAsync(request.SpaceId, request.PackageId, ct).ConfigureAwait(false);

        return new ListBuiltInPackageVersionsResponseData { Versions = versions };
    }

    public async Task<PagedResult<BuiltInPackageDto>> ListPackagePageAsync(BuiltInPackageListRequest request, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(request.SpaceId.GetValueOrDefault(), ct).ConfigureAwait(false);
        var page = await browser.ListPackagesAsync(feed.Id, request.Filter, request.Skip, request.Take, ct).ConfigureAwait(false);

        return new PagedResult<BuiltInPackageDto> { Items = page.Packages, TotalCount = page.TotalCount };
    }

    // Versions are ordered by version precedence, which only the parsed versions know, so the page is cut from the ordered list.
    public async Task<PagedResult<BuiltInPackageVersionDto>> ListVersionPageAsync(BuiltInPackageVersionListRequest request, CancellationToken ct)
    {
        var versions = await ListVersionsNewestFirstAsync(request.SpaceId, request.PackageId, ct).ConfigureAwait(false);

        return new PagedResult<BuiltInPackageVersionDto> { Items = versions.Skip(request.Skip).Take(request.Take).ToList(), TotalCount = versions.Count };
    }

    private async Task<List<BuiltInPackageVersionDto>> ListVersionsNewestFirstAsync(int? spaceId, string packageId, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(spaceId.GetValueOrDefault(), ct).ConfigureAwait(false);
        var versions = await packages.ListVersionsAsync(feed.Id, packageId ?? string.Empty, ct).ConfigureAwait(false);

        if (versions.Count == 0)
            throw new BuiltInPackageNotFoundException(feed.Id, packageId, null);

        var usage = await browser.GetUsageAsync(feed.Id, packageId ?? string.Empty, ct).ConfigureAwait(false);
        var newestFirst = PackageVersionFilter.SortByVersionDescending(versions.Select(v => v.Version));

        return newestFirst.Select(v => ToDtoWithUsage(versions.First(p => p.Version == v), usage)).ToList();
    }

    public async Task<BuiltInPackageVersionDto> GetVersionAsync(GetBuiltInPackageVersionRequest request, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(request.SpaceId.GetValueOrDefault(), ct).ConfigureAwait(false);
        var package = await packages.GetAsync(feed.Id, request.PackageId ?? string.Empty, request.Version ?? string.Empty, ct).ConfigureAwait(false);

        return package == null ? throw new BuiltInPackageNotFoundException(feed.Id, request.PackageId, request.Version) : BuiltInPackageMapper.ToDto(package, withFacts: true);
    }

    private static BuiltInPackageVersionDto ToDtoWithUsage(BuiltInPackage package, Dictionary<int, BuiltInVersionUsage> usage)
    {
        var dto = BuiltInPackageMapper.ToDto(package);

        if (!usage.TryGetValue(package.Id, out var used)) return dto;

        dto.UsedByReleaseCount = used.ReleaseCount;
        dto.UsedBy = used.Newest;
        dto.IsUsedOutOfSight = used.IsUsedOutOfSight;

        return dto;
    }
}
