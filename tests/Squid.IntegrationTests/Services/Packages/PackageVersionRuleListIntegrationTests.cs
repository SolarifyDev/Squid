using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Packages.Versioning;
using Squid.Core.Services.Packages.Versioning.Exceptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Models.PackageVersioning;
using Squid.Message.Requests.PackageVersioning;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// The version-rule list queries against real Postgres: the legacy list's SQL (the feed check, then the rules), captured from the unmodified
/// service on main and pinned here, and the canonical page built beside it from the same rows and order — by package id, then row id —
/// counted over the feed, other feeds left out, a feed of another space not found. Rules are space-level: no role scope narrows them.
/// </summary>
public class PackageVersionRuleListIntegrationTests : IntegrationTestBase<PackageVersionRuleListIntegrationTests>
{
    private const string LegacySql = """
        SELECT e.space_id AS "SpaceId"
        FROM external_feed AS e
        WHERE e.id = @__feedId_0
        LIMIT 1
        ---
        SELECT p.id, p.created_by, p.created_date, p.feed_id, p.last_modified_by, p.last_modified_date, p.package_id, p.version_template
        FROM package_version_rule AS p
        WHERE p.feed_id = @__feedId_0
        ORDER BY p.package_id
        """;

    public PackageVersionRuleListIntegrationTests() : base("PackageVersionRuleList", "squid_it_package_version_rule_list")
    {
    }

    [Fact]
    public async Task LegacyListQuery_SendsExactlyTheSqlMainSent()
    {
        var feedId = await InsertFeedAsync(spaceId: 1);
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IPackageVersionRuleService>(service => service.ListRulesAsync(1, feedId, CancellationToken.None), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(LegacySql);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 1)]
    public async Task Page_IsTheLegacyOrderCut_CountsTheFeed_AndLeavesOtherFeedsOut(int skip, int take)
    {
        var feedId = await InsertFeedAsync(spaceId: 1);
        var otherFeedId = await InsertFeedAsync(spaceId: 1);

        await InsertRulesAsync(feedId, "Zeta.App", "Alpha.App", "Mid.App");
        await InsertRulesAsync(otherFeedId, "Other.App");

        var all = await Run<IPackageVersionRuleService, List<PackageVersionRuleDto>>(service => service.ListRulesAsync(1, feedId, CancellationToken.None));
        var page = await Run<IPackageVersionRuleService, PagedResult<PackageVersionRuleDto>>(service => service.ListRulePageAsync(new PackageVersionRuleListRequest { SpaceId = 1, FeedId = feedId, Skip = skip, Take = take }, CancellationToken.None));

        page.TotalCount.ShouldBe(3);
        page.Items.Select(r => r.PackageId).ShouldBe(all.Skip(skip).Take(take).Select(r => r.PackageId));
        all.Select(r => r.PackageId).ShouldBe(["Alpha.App", "Mid.App", "Zeta.App"]);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public async Task Page_OfAFeedOfAnotherSpaceOrNoFeed_IsNotFound(int feedSpaceId, bool feedExists)
    {
        var feedId = feedExists ? await InsertFeedAsync(feedSpaceId) : 987654;

        await Should.ThrowAsync<PackageVersionFeedNotFoundException>(() => Run<IPackageVersionRuleService, PagedResult<PackageVersionRuleDto>>(service => service.ListRulePageAsync(new PackageVersionRuleListRequest { SpaceId = 1, FeedId = feedId }, CancellationToken.None)));
    }

    private async Task<int> InsertFeedAsync(int spaceId)
    {
        var feed = new ExternalFeed { FeedType = "Helm", FeedUri = "http://127.0.0.1:9/", Name = $"rules-{Guid.NewGuid():N}", Slug = $"rules-{Guid.NewGuid():N}", SpaceId = spaceId, Properties = "{}", PackageAcquisitionLocationOptions = "[]" };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(feed);
            await unitOfWork.SaveChangesAsync();
        });

        return feed.Id;
    }

    private Task InsertRulesAsync(int feedId, params string[] packageIds) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        foreach (var packageId in packageIds) await repository.InsertAsync(new PackageVersionRule { FeedId = feedId, PackageId = packageId, VersionTemplate = "1.0.{counter}" });

        await unitOfWork.SaveChangesAsync();
    });
}
