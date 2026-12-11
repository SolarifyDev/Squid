using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.ExternalFeeds;

/// <summary>
/// The feed list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and pinned
/// here, and the canonical page built beside it from the same space filter — ordered by id, counted over the whole space, other spaces left out.
/// Feeds are space-level: no role scope narrows them, so there is no scoped variant to pin.
/// </summary>
public class ExternalFeedDataProviderListTests : IntegrationTestBase<ExternalFeedDataProviderListTests>
{
    private const string LegacySql = """
        SELECT count(*)::int
        FROM external_feed AS e
        WHERE e.space_id = @__spaceId_Value_0
        ---
        SELECT e.id, e.created_by, e.created_date, e.feed_type, e.feed_uri, e.last_modified_by, e.last_modified_date, e.name, e.package_acquisition_location_options, e.password, e.properties, e.slug, e.space_id, e.username
        FROM external_feed AS e
        WHERE e.space_id = @__spaceId_Value_0
        LIMIT @__p_2 OFFSET @__p_1
        """;

    public ExternalFeedDataProviderListTests() : base("ExternalFeedDataProviderList", "squid_it_external_feed_list")
    {
    }

    [Fact]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent()
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IExternalFeedDataProvider>(provider => provider.GetExternalFeedPagingAsync(1, 3, 10), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(LegacySql);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 5)]
    [InlineData(3, 1)]
    public async Task Page_IsOrderedById_CountsTheWholeSpace_AndLeavesOtherSpacesOut(int skip, int take)
    {
        var spaceA = await InsertFeedsAsync(spaceId: 41, "charlie", "alpha", "bravo");

        await InsertFeedsAsync(spaceId: 42, "foreign");

        var page = await Run<IExternalFeedDataProvider, Squid.Message.Response.PagedResult<ExternalFeed>>(provider => provider.GetExternalFeedPageAsync(41, skip, take));

        page.TotalCount.ShouldBe(3);
        page.Items.Select(f => f.Id).ShouldBe(spaceA.Order().Skip(skip).Take(take));
    }

    [Fact]
    public async Task Page_DecryptsStoredPasswords_LikeTheLegacyList()
    {
        var feed = new ExternalFeed { FeedType = "Helm", FeedUri = "http://127.0.0.1:9/", Name = "secret", Slug = "secret", SpaceId = 43, Password = "plain-in", Properties = "{}", PackageAcquisitionLocationOptions = "[]" };

        await Run<IExternalFeedDataProvider>(provider => provider.AddExternalFeedAsync(feed));

        var page = await Run<IExternalFeedDataProvider, Squid.Message.Response.PagedResult<ExternalFeed>>(provider => provider.GetExternalFeedPageAsync(43, 0, 10));
        var legacy = await Run<IExternalFeedDataProvider, (int, List<ExternalFeed>)>(provider => provider.GetExternalFeedPagingAsync(43, 1, 10));

        page.Items.Single().Password.ShouldBe("plain-in");
        page.Items.Single().Password.ShouldBe(legacy.Item2.Single().Password);
    }

    private async Task<List<int>> InsertFeedsAsync(int spaceId, params string[] names)
    {
        var feeds = names.Select(n => new ExternalFeed { FeedType = "Helm", FeedUri = "http://127.0.0.1:9/", Name = n, Slug = $"{n}-{spaceId}", SpaceId = spaceId, Properties = "{}", PackageAcquisitionLocationOptions = "[]" }).ToList();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var feed in feeds) await repository.InsertAsync(feed);

            await unitOfWork.SaveChangesAsync();
        });

        return feeds.Select(f => f.Id).ToList();
    }
}
