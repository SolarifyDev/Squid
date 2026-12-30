using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Http;
using Squid.Core.Settings.ExternalFeeds;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Deployments.ExternalFeeds;

/// <summary>
/// A strategy says why a listing stopped (an HTTP error on the first page or a later one), so a release does not take the latest from a partial or
/// refused list; ListVersionsAsync keeps answering exactly what it always did for the version picker (what was read, or nothing).
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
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
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldBe("Docker registry returned an invalid response.");
    }

    [Fact]
    public async Task Helm_CancellingWhileTheIndexIsStalled_InterruptsTheRead()
    {
        // Hand the parser a real HTTP response whose server never finishes sending the body.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var headers = client.GetAsync($"http://{listener.LocalEndpoint}/index.yaml", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
        await using var stream = connection.GetStream();
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 1024\r\n\r\nentries:\n"u8.ToArray(), timeout.Token);
        using var response = await headers;
        var strategy = new HelmPackageVersionStrategy(Factory(new Stub([response])));
        using var cancellation = new CancellationTokenSource();
        var listing = Task.Run(() =>
        {
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(200));
            return strategy.ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", cancellation.Token);
        });

        await Should.ThrowAsync<OperationCanceledException>(() => listing.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task Helm_AnUnreadableIndex_IsAFailure_NotAnEmptyListing()
    {
        var listing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "entries: [unclosed")])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldBe("Helm repository returned an invalid index.");
    }

    [Fact]
    public async Task Docker_CyclicNextLink_StopsInsteadOfPagingForever()
    {
        var first = Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""");
        first.Headers.Add("Link", "<https://registry.example.com/v2/web/tags/list?n=100>; rel=\"next\"");

        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([first])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeFalse();
        listing.Versions.ShouldBe(["1.0.0"]);
    }

    [Fact]
    public async Task Docker_CrossOriginNextLink_IsRefused_SoAuthorizationIsNeverForwarded()
    {
        var first = Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""");
        first.Headers.Add("Link", "<https://attacker.example.net/v2/web/tags/list?n=100>; rel=\"next\"");

        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([first])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldContain("cross-origin");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Docker_InitialBearerAcquisitionLeavesOneRefreshForPagination(bool rejectRefreshedToken)
    {
        const string realm = "https://registry.example.com/token";
        var firstPage = Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""");
        firstPage.Headers.Add("Link", "</v2/web/tags/list?n=100&last=1.0.0>; rel=\"next\"");
        var lastPage = rejectRefreshedToken ? BearerChallenge(realm) : Answer(HttpStatusCode.OK, """{"tags":["2.0.0"]}""");
        var responses = new Stub([
            BearerChallenge(realm), Answer(HttpStatusCode.OK, """{"token":"initial"}"""), firstPage,
            BearerChallenge(realm), Answer(HttpStatusCode.OK, """{"token":"refreshed"}"""), lastPage
        ]);

        var listing = await new DockerPackageVersionStrategy(Factory(responses))
            .ReadVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBe(!rejectRefreshedToken);
        listing.Versions.ShouldBe(rejectRefreshedToken ? ["1.0.0"] : ["1.0.0", "2.0.0"]);
    }

    [Theory]
    [InlineData("https://docker.elastic.co", "https://docker-auth.elastic.co/auth", true)]
    [InlineData("https://registry.cn-hangzhou.aliyuncs.com", "https://dockerauth.cn-hangzhou.aliyuncs.com/auth", true)]
    [InlineData("https://registry.example.com", "https://registry.example.com/token", true)]
    [InlineData("https://hub.docker.com", "https://auth.docker.io/token", true)]
    [InlineData("http://10.0.0.5:5000", "http://10.0.0.5:5000/token", true)]
    [InlineData("https://registry.example.com", "http://token.example.net/token", false)]
    [InlineData("https://registry.example.com", "https://10.0.0.5/token", false)]
    [InlineData("https://registry.example.com", "https://127.0.0.1/token", false)]
    public async Task Docker_AllowsSameOriginAndPublicHttpsTokenEndpointsOnly(string registryUri, string realm, bool allowed)
    {
        var responses = new Stub(allowed
            ? [BearerChallenge(realm), Answer(HttpStatusCode.OK, """{"token":"registry-token"}"""), Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""")]
            : [BearerChallenge(realm)]);
        var feed = new ExternalFeed { FeedType = "Docker", FeedUri = registryUri, Username = "user", Password = "secret" };

        var listing = await new DockerPackageVersionStrategy(Factory(responses)).ReadCompleteVersionsAsync(feed, "web", default);

        listing.Completed.ShouldBe(allowed);
        if (allowed)
            responses.Requests[1].ShouldBe((new Uri(realm).Host, "Basic"));
    }

    [Fact]
    public async Task Docker_FollowsSafeRedirectsAndStripsAuthorizationCrossOrigin()
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
        redirect.Headers.Location = new Uri("https://cdn.example.net/v2/web/tags/list");
        var responses = new Stub([redirect, Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""")]);
        var feed = new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.k8s.io", Username = "user", Password = "secret" };

        var listing = await new DockerPackageVersionStrategy(Factory(responses)).ReadCompleteVersionsAsync(feed, "web", default);

        listing.Completed.ShouldBeTrue();
        listing.Versions.ShouldBe(["1.0.0"]);
        responses.Requests[0].ShouldBe(("registry.k8s.io", "Basic"));
        responses.Requests[1].ShouldBe(("cdn.example.net", null));
    }

    [Fact]
    public async Task Helm_FollowsSafeRedirectsAndStripsAuthorizationCrossOrigin()
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
        redirect.Headers.Location = new Uri("https://cdn.bitnami.com/bitnami/index.yaml");
        var responses = new Stub([redirect, Answer(HttpStatusCode.OK, "entries:\n  web:\n    - version: 1.0.0\n")]);
        var feed = new ExternalFeed { FeedType = "Helm", FeedUri = "https://charts.bitnami.com/bitnami", Username = "user", Password = "secret" };

        var listing = await new HelmPackageVersionStrategy(Factory(responses)).ReadCompleteVersionsAsync(feed, "web", default);

        listing.Completed.ShouldBeTrue();
        listing.Versions.ShouldBe(["1.0.0"]);
        responses.Requests[0].ShouldBe(("charts.bitnami.com", "Basic"));
        responses.Requests[1].ShouldBe(("cdn.bitnami.com", null));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task Docker_MarksTransientHttpFailures(HttpStatusCode status, bool expectedTransient)
    {
        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([Answer(status)])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", default);

        listing.Completed.ShouldBeFalse();
        listing.IsTransient.ShouldBe(expectedTransient);
    }

    [Theory]
    [InlineData("<>; rel=\"next\"")]
    [InlineData("<https://[invalid>/tags>; rel=\"next\"")]
    public async Task Docker_InvalidNextPageFailsStrictListingAndKeepsPickerResults(string link)
    {
        HttpResponseMessage Page()
        {
            var response = Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""");
            response.Headers.Add("Link", link);
            return response;
        }

        var feed = new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" };
        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([Page()]))).ReadCompleteVersionsAsync(feed, "web", default);
        var picker = await new DockerPackageVersionStrategy(Factory(new Stub([Page()]))).ListVersionsAsync(feed, "web", default);

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldContain("invalid next-page link");
        picker.ShouldBe(["1.0.0"]);
    }

    [Fact]
    public async Task Docker_ARepositoryNameWithUnsupportedSegments_IsRefusedBeforeAnyRequest()
    {
        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([])))
            .ReadVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "team/../web", CancellationToken.None);

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldContain("unsupported path segments");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidFeedAddress_IsRedactedInListingFailure(bool helm)
    {
        var factory = Factory(new Stub([]));
        IPackageVersionStrategy strategy = helm ? new HelmPackageVersionStrategy(factory) : new DockerPackageVersionStrategy(factory);
        var feed = new ExternalFeed { FeedUri = "ftp://robot:secret@packages.example.com/feed" };

        var listing = await strategy.ReadVersionsAsync(feed, "web", default);

        listing.Completed.ShouldBeFalse();
        listing.Failure.ShouldContain("packages.example.com/feed");
        listing.Failure.ShouldNotContain("robot");
        listing.Failure.ShouldNotContain("secret");
    }

    // Helm strict mode reads the same chart when only its casing differs; a trigger must not silently stop matching an existing chart.
    [Fact]
    public async Task Helm_StrictMatchingIsCaseInsensitive()
    {
        const string index = """
            entries:
              Web:
                - version: 2.0.0
            """;

        var listing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeTrue();
        listing.Versions.ShouldBe(["2.0.0"]);
    }

    [Fact]
    public async Task Helm_StrictModeFailsWhenTheChartExceedsTheEnumerationCap()
    {
        const string index = """
            entries:
              web:
                - version: 3.0.0
                - version: 2.0.0
                - version: 1.0.0
            """;
        var previous = System.Environment.GetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar);
        System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, "2");

        try
        {
            var strict = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
                .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
            var manual = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
                .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
            var picker = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
                .ListVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

            strict.Completed.ShouldBeFalse();
            strict.Failure.ShouldContain("enumeration limit");
            strict.Failure.ShouldContain(PackageVersionEnumerationCap.MaxItemsEnvVar);
            manual.Completed.ShouldBeTrue();
            manual.Versions.ShouldBe(["3.0.0", "2.0.0"]);
            picker.ShouldBe(["3.0.0", "2.0.0"]);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, previous);
        }
    }

    [Fact]
    public async Task Helm_StrictModeAcceptsAChartThatExactlyReachesTheEnumerationCap()
    {
        const string index = """
            entries:
              web:
                - version: 2.0.0
                - version: 1.0.0
                - null
            """;
        var previous = System.Environment.GetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar);
        System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, "2");

        try
        {
            var listing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
                .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

            listing.Completed.ShouldBeTrue();
            listing.Versions.ShouldBe(["2.0.0", "1.0.0"]);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, previous);
        }
    }

    [Fact]
    public async Task Helm_NonEmptyEntriesSequence_IsStructurallyInvalid()
    {
        var strict = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "entries: [1, 2]")])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var picker = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "entries: [1, 2]")])))
            .ListVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var empty = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "entries: []")])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        strict.Completed.ShouldBeFalse();
        strict.Failure.ShouldBe("Helm repository returned an invalid index.");
        picker.ShouldBeEmpty();
        empty.Completed.ShouldBeTrue();
        empty.Versions.ShouldBeEmpty();
    }

    [Fact]
    public void Helm_MaxIndexBytes_RejectsInvalidAndOutOfRangeValues()
    {
        var setting = new ExternalFeedSetting();
        setting.HelmMaxIndexBytes.ShouldBe(ExternalFeedSetting.DefaultHelmMaxIndexBytes);

        setting.HelmMaxIndexBytes = 0;
        setting.HelmMaxIndexBytes.ShouldBe(ExternalFeedSetting.DefaultHelmMaxIndexBytes);

        setting.HelmMaxIndexBytes = -1;
        setting.HelmMaxIndexBytes.ShouldBe(ExternalFeedSetting.DefaultHelmMaxIndexBytes);

        setting.HelmMaxIndexBytes = 1;
        setting.HelmMaxIndexBytes.ShouldBe(ExternalFeedSetting.MinHelmIndexBytes);

        setting.HelmMaxIndexBytes = ExternalFeedSetting.MaxHelmIndexBytesHardLimit + 1;
        setting.HelmMaxIndexBytes.ShouldBe(ExternalFeedSetting.MaxHelmIndexBytesHardLimit);
    }

    // The strict reader walks the event stream: a chart it does not watch is never interpreted, so a broken one elsewhere cannot fail the
    // listing that only needs its own chart.
    [Fact]
    public async Task Helm_StrictModeSkipsChartsItDoesNotRead_WithoutInterpretingThem()
    {
        const string index = """
            entries:
              broken:
                - created: 2024-01-01
                - "not-an-entry"
              web:
                - version: 2.0.0
                  dependencies:
                    - name: redis
                      version: 9.9.9
                    - name: postgres
                      version: 8.8.8
                - version: 1.0.0
              trailing:
                - version: 7.0.0
            """;

        var listing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeTrue();
        // Nested dependency versions are not chart versions of `web`.
        listing.Versions.ShouldBe(["2.0.0", "1.0.0"]);
    }

    [Fact]
    public async Task Helm_StrictModeStillRejectsAnUnreadableIndex()
    {
        var notAnIndex = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "charts: []")])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var brokenEntry = await new HelmPackageVersionStrategy(Factory(new Stub(
                [Answer(HttpStatusCode.OK, "entries:\n  web:\n    - created: 2024-01-01\n")])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var twoDocuments = await new HelmPackageVersionStrategy(Factory(new Stub(
                [Answer(HttpStatusCode.OK, "entries:\n  web:\n    - version: 1.0.0\n---\nentries:\n  web:\n    - version: 2.0.0\n")])))
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        notAnIndex.Completed.ShouldBeFalse();
        brokenEntry.Completed.ShouldBeFalse();
        twoDocuments.Completed.ShouldBeFalse();
        twoDocuments.Versions.ShouldBeEmpty();
    }

    // An OCI reference is selectable as a Helm feed, so the failure must say what to do instead of reporting the address as a bad URL.
    [Fact]
    public async Task Helm_OciReference_IsReportedAsUnsupported()
    {
        var strict = await new HelmPackageVersionStrategy(Factory(new Stub([])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "oci://registry.example.com/charts" }, "web", CancellationToken.None);
        var picker = await new HelmPackageVersionStrategy(Factory(new Stub([])))
            .ListVersionsAsync(new ExternalFeed { FeedUri = "oci://registry.example.com/charts" }, "web", CancellationToken.None);

        strict.Completed.ShouldBeFalse();
        strict.Failure.ShouldContain("Container Registry");
        strict.Failure.ShouldNotContain("not a valid URL");
        picker.ShouldBeEmpty();
    }

    // The byte cap is enforced on the bytes the parser actually reads for triggers, while manual picker and manual release keep reading.
    [Fact]
    public async Task Helm_IndexWithoutContentLength_StillEnforcesTheByteCap()
    {
        var index = "entries:\n  web:\n    - version: 1.0.0\n" + new string(' ', 4096);
        HttpResponseMessage Response()
        {
            var content = new UnmeasuredContent(index);
            content.Headers.ContentLength.ShouldBeNull();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
        var smallCap = new ExternalFeedSetting { HelmMaxIndexBytes = 1024 };

        var strict = await new HelmPackageVersionStrategy(Factory(new Stub([Response()])), smallCap)
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var manual = await new HelmPackageVersionStrategy(Factory(new Stub([Response()])), smallCap)
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var picker = await new HelmPackageVersionStrategy(Factory(new Stub([Response()])), smallCap)
            .ListVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        strict.Completed.ShouldBeFalse();
        strict.Failure.ShouldContain("too large");
        manual.Completed.ShouldBeTrue();
        manual.Versions.ShouldBe(["1.0.0"]);
        picker.ShouldBe(["1.0.0"]);
    }

    [Fact]
    public async Task Helm_NullChartAndEmptyEntries_AreEmptyListings()
    {
        const string index = """
            entries:
              nullchart: null
              emptychart:
              web:
                - null
                - version: 1.0.0
            """;
        const string noEntries = "entries:";

        var nullChart = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "nullchart", CancellationToken.None);
        var emptyChart = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "emptychart", CancellationToken.None);
        var nullEntry = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var missing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, noEntries)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        nullChart.Completed.ShouldBeTrue();
        nullChart.Versions.ShouldBeEmpty();
        emptyChart.Completed.ShouldBeTrue();
        emptyChart.Versions.ShouldBeEmpty();
        nullEntry.Completed.ShouldBeTrue();
        nullEntry.Versions.ShouldBe(["1.0.0"]);
        missing.Completed.ShouldBeTrue();
        missing.Versions.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Docker_IncompleteListingAtTheTagCap_FailsForTriggersAndKeepsPickerResults(bool hasNextPage)
    {
        HttpResponseMessage Page()
        {
            var page = Answer(HttpStatusCode.OK, hasNextPage
                ? """{"tags":["3.0.0","2.0.0"]}"""
                : """{"tags":["3.0.0","2.0.0","1.0.0"]}""");
            if (hasNextPage) page.Headers.Add("Link", "</v2/web/tags/list?n=100&last=2.0.0>; rel=next");
            return page;
        }

        var feed = new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" };
        var previous = System.Environment.GetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar);
        System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, "2");

        try
        {
            var strict = await new DockerPackageVersionStrategy(Factory(new Stub([Page()])))
                .ReadCompleteVersionsAsync(feed, "web", CancellationToken.None);
            var manual = await new DockerPackageVersionStrategy(Factory(new Stub([Page()])))
                .ReadVersionsAsync(feed, "web", CancellationToken.None);
            var picker = await new DockerPackageVersionStrategy(Factory(new Stub([Page()])))
                .ListVersionsAsync(feed, "web", CancellationToken.None);

            strict.Completed.ShouldBeFalse();
            strict.Failure.ShouldContain(PackageVersionEnumerationCap.MaxItemsEnvVar);
            strict.Versions.ShouldBe(["3.0.0", "2.0.0"]);
            manual.Completed.ShouldBeTrue();
            manual.Versions.ShouldBe(strict.Versions);
            picker.ShouldBe(strict.Versions);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, previous);
        }
    }

    // A compressed index is expanded before the cap is applied, so gzip cannot smuggle a document past the limit.
    [Fact]
    public async Task Helm_GzipIndex_IsDecompressedBeforeTheByteCap()
    {
        var index = "entries:\n  web:\n    - version: 1.0.0\n" + new string(' ', 4096);

        var allowed = await new HelmPackageVersionStrategy(Factory(new Stub([Gzip(index)])), new ExternalFeedSetting { HelmMaxIndexBytes = 8192 })
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        var refused = await new HelmPackageVersionStrategy(Factory(new Stub([Gzip(index)])), new ExternalFeedSetting { HelmMaxIndexBytes = 1024 })
            .ReadCompleteVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        allowed.Completed.ShouldBeTrue();
        allowed.Versions.ShouldBe(["1.0.0"]);
        refused.Completed.ShouldBeFalse();
        refused.Failure.ShouldContain("too large");
    }

    private static HttpResponseMessage Gzip(string body)
    {
        using var buffer = new MemoryStream();

        using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(body));

        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentEncoding.Add("gzip");

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body = "") => new(status) { Content = new StringContent(body) };

    private static HttpResponseMessage BearerChallenge(string realm)
    {
        var response = Answer(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Add(new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", $"realm=\"{realm}\""));
        return response;
    }

    /// <summary>A response that cannot advertise a length, like a chunked HTTP/1.1 answer.</summary>
    private sealed class UnmeasuredContent(string body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(body)).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static ISquidHttpClientFactory Factory(Stub stub)
    {
        var factory = new Mock<ISquidHttpClientFactory>();

        factory.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(stub, disposeHandler: false));

        return factory.Object;
    }

    private sealed class Stub(IEnumerable<HttpResponseMessage> answers) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _answers = new(answers);
        public List<(string Host, string AuthScheme)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri.Host, request.Headers.Authorization?.Scheme));
            return Task.FromResult(_answers.Dequeue());
        }
    }
}
