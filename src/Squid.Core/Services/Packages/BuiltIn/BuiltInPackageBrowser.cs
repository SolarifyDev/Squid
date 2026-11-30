using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>One page of the package list and how many packages match in all.</summary>
public sealed record BuiltInPackagePage(int TotalCount, List<BuiltInPackageDto> Packages);

/// <summary>What the feed holds, added up.</summary>
public sealed record BuiltInRepositoryTotals(int PackageCount, int VersionCount, long TotalSizeBytes);

/// <summary>The releases that select one stored version: how many, and the newest few.</summary>
public sealed record BuiltInVersionUsage(int ReleaseCount, List<BuiltInPackageReleaseUsageDto> Newest);

/// <summary>The read side the repository page needs beyond <see cref="IBuiltInPackageDataProvider"/>, a sibling so that interface does not widen.</summary>
public interface IBuiltInPackageBrowser : IScopedDependency
{
    /// <summary>The packages whose id contains <paramref name="filter"/> (all when empty), ordered by id, one page of them.</summary>
    Task<BuiltInPackagePage> ListPackagesAsync(int feedId, string filter, int skip, int take, CancellationToken ct);

    /// <summary>For each version of the package (by row id) that a release selects, which releases do. A version no release selects is absent.</summary>
    Task<Dictionary<int, BuiltInVersionUsage>> GetUsageAsync(int feedId, string packageId, CancellationToken ct);

    Task<BuiltInRepositoryTotals> GetTotalsAsync(int feedId, CancellationToken ct);
}

public sealed class BuiltInPackageBrowser(IRepository repository) : IBuiltInPackageBrowser
{
    public const int MaxUsedBy = 5;

    public async Task<BuiltInPackagePage> ListPackagesAsync(int feedId, string filter, int skip, int take, CancellationToken ct)
    {
        var lowered = filter?.Trim().ToLowerInvariant() ?? string.Empty;
        var groups = repository.QueryNoTracking<BuiltInPackage>(p => p.FeedId == feedId && p.PackageId.ToLower().Contains(lowered)).GroupBy(p => p.PackageId);

        var total = await groups.CountAsync(ct).ConfigureAwait(false);
        var page = await groups
            .Select(g => new BuiltInPackageDto { PackageId = g.Key, VersionCount = g.Count(), LastPublishedDate = g.Max(p => p.PublishedDate), TotalSizeBytes = g.Sum(p => p.BlobDeletedDate == null ? p.SizeBytes : 0) })
            .OrderBy(p => p.PackageId).Skip(skip).Take(take)
            .ToListAsync(ct).ConfigureAwait(false);

        await FillHighestVersionsAsync(feedId, page, ct).ConfigureAwait(false);

        return new BuiltInPackagePage(total, page);
    }

    public async Task<Dictionary<int, BuiltInVersionUsage>> GetUsageAsync(int feedId, string packageId, CancellationToken ct)
    {
        var rows = await QueryUsageRowsAsync(feedId, packageId, ct).ConfigureAwait(false);

        return rows.GroupBy(r => r.PackageRowId).ToDictionary(g => g.Key, g => new BuiltInVersionUsage((int)g.First().Total, g.Where(r => r.ProjectId.HasValue).Select(ToUsageDto).ToList()));
    }

    public async Task<BuiltInRepositoryTotals> GetTotalsAsync(int feedId, CancellationToken ct)
    {
        var versions = repository.QueryNoTracking<BuiltInPackage>(p => p.FeedId == feedId);

        var versionCount = await versions.CountAsync(ct).ConfigureAwait(false);
        var packageCount = await versions.Select(p => p.PackageId).Distinct().CountAsync(ct).ConfigureAwait(false);
        var size = await versions.Where(p => p.BlobDeletedDate == null).SumAsync(p => p.SizeBytes, ct).ConfigureAwait(false);

        return new BuiltInRepositoryTotals(packageCount, versionCount, size);
    }

    private async Task FillHighestVersionsAsync(int feedId, List<BuiltInPackageDto> page, CancellationToken ct)
    {
        if (page.Count == 0) return;

        var ids = page.Select(p => p.PackageId).ToList();

        var versions = await repository.QueryNoTracking<BuiltInPackage>(p => p.FeedId == feedId && ids.Contains(p.PackageId))
            .Select(p => new BuiltInVersionRow { Id = p.Id, PackageId = p.PackageId, Version = p.Version, PublishedDate = p.PublishedDate })
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var package in page)
            package.HighestVersion = BuiltInVersionOrder.HighestVersion(versions.Where(v => v.PackageId == package.PackageId));
    }

    // The selection condition is ReleaseSelectionSql's, the one the delete and replace guards use, so the list can never name a release the guards ignore or the reverse.
    // The columns are named the way the context's naming convention maps the properties of UsageRow.
    // The release and project are left-joined: a selection whose release row is gone still counts, because the guards count it.
    private Task<List<UsageRow>> QueryUsageRowsAsync(int feedId, string packageId, CancellationToken ct)
    {
        var matches = ReleaseSelectionSql.Matches("sel", "b.feed_id", "b.package_id", "b.version");

        return repository.Database.SqlQueryRaw<UsageRow>($$"""
            WITH hits AS (
                SELECT DISTINCT b.id AS pid, sel.release_id AS rid
                FROM builtin_package b JOIN release_selected_package sel ON {{matches}}
                WHERE b.feed_id = {0} AND lower(b.package_id) = lower({1})),
            ranked AS (
                SELECT h.pid, h.rid, rel.version AS release_version, rel.project_id, pr.name AS project_name,
                       count(*) OVER (PARTITION BY h.pid) AS total,
                       row_number() OVER (PARTITION BY h.pid ORDER BY rel.created_date DESC NULLS LAST, h.rid DESC) AS rn
                FROM hits h LEFT JOIN release rel ON rel.id = h.rid LEFT JOIN project pr ON pr.id = rel.project_id)
            SELECT pid AS package_row_id, rid AS release_id, release_version, project_id, project_name, total
            FROM ranked WHERE rn <= {{MaxUsedBy}}
            ORDER BY pid, rn
            """, feedId, packageId).ToListAsync(ct);
    }

    private static BuiltInPackageReleaseUsageDto ToUsageDto(UsageRow row)
    {
        return new BuiltInPackageReleaseUsageDto { ProjectId = row.ProjectId.GetValueOrDefault(), ProjectName = row.ProjectName, ReleaseId = row.ReleaseId, ReleaseVersion = row.ReleaseVersion };
    }

    public sealed class UsageRow
    {
        public int PackageRowId { get; set; }

        public int ReleaseId { get; set; }

        public string ReleaseVersion { get; set; }

        public int? ProjectId { get; set; }

        public string ProjectName { get; set; }

        public long Total { get; set; }
    }
}
