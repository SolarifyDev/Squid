using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Http;

namespace Squid.UnitTests.Services.Deployments.ExternalFeeds;

/// <summary>
/// A strategy says why a listing stopped (an HTTP error on the first page or a later one), so a release does not take the latest from a partial or
/// refused list; ListVersionsAsync keeps answering exactly what it always did for the version picker (what was read, or nothing).
/// </summary>
public class FeedVersionListingTests
{
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "HTTP 403 Forbidden")]
    [InlineData(HttpStatusCode.NotFound, "HTTP 404 Not Found")]
    public async Task GitHub_AnErrorOnTheFirstPage_IsAFailure_AndTheListStaysEmpty(HttpStatusCode status, string failure)
    {
        var sut = new GitHubPackageVersionStrategy(Factory(new Stub([Answer(status)])));

        var listing = await sut.ReadVersionsAsync(new ExternalFeed(), "acme/web", CancellationToken.None);

        (listing.Failure, listing.Versions.Count).ShouldBe((failure, 0));
        (await new GitHubPackageVersionStrategy(Factory(new Stub([Answer(status)]))).ListVersionsAsync(new ExternalFeed(), "acme/web", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task GitHub_AnErrorOnALaterPage_IsAFailure_HoldingWhatWasRead()
    {
        var first = Answer(HttpStatusCode.OK, """[{"tag_name":"1.0.0"}]""");
        first.Headers.Add("Link", "<https://api.github.com/repos/acme/web/releases?page=2>; rel=\"next\"");

        var listing = await new GitHubPackageVersionStrategy(Factory(new Stub([first, Answer(HttpStatusCode.InternalServerError)]))).ReadVersionsAsync(new ExternalFeed(), "acme/web", CancellationToken.None);

        listing.Failure.ShouldBe("HTTP 500 Internal Server Error");
        listing.Versions.ShouldBe(["1.0.0"]);
        listing.Completed.ShouldBeFalse();
    }

    [Fact]
    public async Task Helm_AnUnauthorizedIndex_IsAFailure()
    {
        var listing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.Unauthorized)]))).ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        listing.Failure.ShouldBe("HTTP 401 Unauthorized");
    }

    [Fact]
    public async Task Docker_ARefusedRegistry_IsAFailure()
    {
        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.Forbidden)]))).ReadVersionsAsync(new ExternalFeed { FeedType = "Docker Container Registry", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

        listing.Failure.ShouldBe("HTTP 403 Forbidden");
    }

    [Fact]
    public async Task ACompleteListing_HasNoFailure()
    {
        var listing = await new GitHubPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, """[{"tag_name":"2.0.0"},{"tag_name":"1.0.0"}]""")]))).ReadVersionsAsync(new ExternalFeed(), "acme/web", CancellationToken.None);

        (listing.Completed, listing.Versions.Count).ShouldBe((true, 2));
    }

    [Fact]
    public async Task Docker_AnUnreadableAnswer_IsAFailure_NotAnEmptyListing()
    {
        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "not json")])))
            .ReadVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldBe("Docker registry returned an invalid response.");
    }

    [Fact]
    public async Task Docker_ReachingTheCapWithAnotherPage_IsAFailure()
    {
        var first = Answer(HttpStatusCode.OK, """{"tags":["1.0.0","1.1.0"]}""");
        first.Headers.Add("Link", "<https://registry.example.com/v2/acme/web/tags/list?n=100&last=1.1.0>; rel=\"next\"");
        var previous = System.Environment.GetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar);
        System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, "2");

        FeedVersionListing listing;
        try
        {
            listing = await new DockerPackageVersionStrategy(Factory(new Stub([first])))
                .ReadVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, previous);
        }

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldContain("enumeration limit");
    }

    [Fact]
    public async Task Helm_AnUnreadableIndex_IsAFailure_NotAnEmptyListing()
    {
        var listing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "entries: [unclosed")])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldBe("Helm repository returned an invalid index.");
    }

    [Fact]
    public async Task Helm_ACompleteIndex_ListsChartVersions()
    {
        const string index = """
            entries:
              web:
                - version: 2.0.0
                - version: 1.0.0
            """;

        var listing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeTrue();
        listing.Versions.ShouldBe(["2.0.0", "1.0.0"]);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body = "") => new(status) { Content = new StringContent(body) };

    private static ISquidHttpClientFactory Factory(Stub stub)
    {
        var factory = new Mock<ISquidHttpClientFactory>();

        factory.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(stub, disposeHandler: false));

        return factory.Object;
    }

    private sealed class Stub(IEnumerable<HttpResponseMessage> answers) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _answers = new(answers);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(_answers.Dequeue());
    }
}
