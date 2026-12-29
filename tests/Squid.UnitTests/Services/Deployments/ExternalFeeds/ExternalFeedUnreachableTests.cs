using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.ExternalFeeds.Exceptions;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageSearch;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;

namespace Squid.UnitTests.Services.Deployments.ExternalFeeds;

/// <summary>A person who looks for a package in a feed that cannot be reached is told which host and why, in Squid's words.</summary>
public class ExternalFeedUnreachableTests
{
    [Theory]
    [InlineData("name", "registry.example.com:8443 was not found (the name does not resolve)")]
    [InlineData("refused", "registry.example.com:8443 refused the connection")]
    [InlineData("certificate", "registry.example.com:8443 could not be reached securely (check its certificate)")]
    [InlineData("time", "registry.example.com:8443 did not answer in time")]
    [InlineData("other", "registry.example.com:8443 could not be reached")]
    public async Task TheHostAndTheKindOfFailure_AreTold(string kind, string expected)
    {
        foreach (var read in Reads(Failure(kind)))
        {
            var thrown = await Should.ThrowAsync<ExternalFeedUnreachableException>(() => read(CancellationToken.None));

            thrown.Message.ShouldBe($"The feed \"Ours\" could not be read: {expected}.");
            thrown.InnerException.ShouldNotBeNull("the log has the library's own words");
        }
    }

    // Whoever stopped waiting reads no answer, and nothing failed.
    [Fact]
    public async Task ACallerWhoStoppedWaiting_IsNoFailureOfTheFeed()
    {
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        foreach (var read in Reads(new TaskCanceledException())) await Should.ThrowAsync<TaskCanceledException>(() => read(stopped.Token));
    }

    [Fact]
    public async Task AFaultOfSquidItself_IsNoFailureOfTheFeed()
    {
        foreach (var read in Reads(new NullReferenceException())) await Should.ThrowAsync<NullReferenceException>(() => read(CancellationToken.None));
    }

    private static IEnumerable<Func<CancellationToken, Task>> Reads(Exception failure)
    {
        var feeds = new Mock<IExternalFeedDataProvider>();
        feeds.Setup(f => f.GetFeedByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ExternalFeed { Id = 1, Name = "Ours", FeedType = "Helm", FeedUri = "https://user:secret@registry.example.com:8443/charts" });
        var search = new Mock<IPackageSearchStrategy>();
        search.Setup(s => s.CanHandle("Helm")).Returns(true);
        search.Setup(s => s.SearchAsync(It.IsAny<ExternalFeed>(), "web", 5, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var versions = new Mock<IPackageVersionStrategy>();
        versions.Setup(s => s.CanHandle("Helm")).Returns(true);
        versions.Setup(s => s.ListVersionsAsync(It.IsAny<ExternalFeed>(), "web", It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        yield return ct => new ExternalFeedPackageSearchService(feeds.Object, [search.Object]).SearchAsync(1, "web", 5, ct);
        yield return ct => new ExternalFeedPackageVersionService(feeds.Object, [versions.Object]).ListVersionsAsync(1, "web", 5, true, null, ct);
    }

    private static Exception Failure(string kind) => kind switch
    {
        "name" => new HttpRequestException(HttpRequestError.NameResolutionError, "nodename nor servname provided"),
        "refused" => new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused", new SocketException((int)SocketError.ConnectionRefused)),
        "certificate" => new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established", new AuthenticationException()),
        "time" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
        _ => new HttpRequestException("An error occurred while sending the request.")
    };
}
