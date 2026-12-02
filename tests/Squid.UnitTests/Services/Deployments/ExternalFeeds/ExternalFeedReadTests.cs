using System.Collections.Generic;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.ExternalFeeds.Exceptions;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Models.Deployments.ExternalFeed;
using Squid.Message.Requests.Deployments.ExternalFeed;

namespace Squid.UnitTests.Services.Deployments.ExternalFeeds;

/// <summary>Reading one feed: only a feed of the request space is found, and a missing feed is reported the way a feed update has always reported it.</summary>
public class ExternalFeedReadTests
{
    private readonly Mock<IMapper> _mapper = new();
    private readonly Mock<IExternalFeedDataProvider> _data = new();
    private readonly ExternalFeedService _sut;

    public ExternalFeedReadTests()
    {
        _sut = new ExternalFeedService(_mapper.Object, _data.Object);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task Get_FindsOnlyAFeedOfTheRequestSpace(int feedSpaceId, bool found)
    {
        var feed = new ExternalFeed { Id = 7, SpaceId = feedSpaceId };

        _data.Setup(d => d.GetFeedByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(feed);
        _mapper.Setup(m => m.Map<ExternalFeedDto>(feed)).Returns(new ExternalFeedDto { Id = 7 });

        var read = () => _sut.GetExternalFeedAsync(new GetExternalFeedRequest { SpaceId = 1, Id = 7 }, CancellationToken.None);

        if (found) (await read()).Data.Id.ShouldBe(7);
        else (await Should.ThrowAsync<ExternalFeedNotFoundException>(read)).FeedId.ShouldBe(7);
    }

    [Fact]
    public async Task Get_OfNoFeed_IsNotFound()
    {
        await Should.ThrowAsync<ExternalFeedNotFoundException>(() => _sut.GetExternalFeedAsync(new GetExternalFeedRequest { SpaceId = 1, Id = 7 }, CancellationToken.None));
    }

    [Fact]
    public async Task Update_OfNoFeed_KeepsTheMessageAFeedUpdateHasAlwaysReported()
    {
        _data.Setup(d => d.GetExternalFeedsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var thrown = await Should.ThrowAsync<ExternalFeedNotFoundException>(() => _sut.UpdateExternalFeedAsync(new UpdateExternalFeedCommand { Id = 7 }, CancellationToken.None));

        thrown.Message.ShouldBe("ExternalFeed not found");
        thrown.InnerException.ShouldBeNull();
        thrown.ShouldBeAssignableTo<IResourceNotFoundException>();
    }
}
