using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds;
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

    // The version picker calls ListVersionsAsync and must keep answering what was readable: reaching the cap is a truncated list, not an empty one.
    [Fact]
    public async Task Docker_ListVersions_ReachingTheCap_ReturnsWhatWasRead_InsteadOfNothing()
    {
        var first = Answer(HttpStatusCode.OK, """{"tags":["1.0.0","1.1.0","1.2.0"]}""");
        first.Headers.Add("Link", "<https://registry.example.com/v2/web/tags/list?n=100&last=1.2.0>; rel=\"next\"");
        var previous = System.Environment.GetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar);
        System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, "2");

        try
        {
            var versions = await new DockerPackageVersionStrategy(Factory(new Stub([first])))
                .ListVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

            versions.ShouldBe(["1.0.0", "1.1.0"]);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, previous);
        }
    }

    [Fact]
    public async Task Docker_CyclicNextLink_StopsInsteadOfPagingForever()
    {
        var first = Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""");
        first.Headers.Add("Link", "<https://registry.example.com/v2/web/tags/list?n=100>; rel=\"next\"");

        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([first])))
            .ReadVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeFalse();
        listing.Versions.ShouldBe(["1.0.0"]);
    }

    [Fact]
    public async Task Docker_CrossOriginNextLink_IsRefused_SoAuthorizationIsNeverForwarded()
    {
        var first = Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""");
        first.Headers.Add("Link", "<https://attacker.example.net/v2/web/tags/list?n=100>; rel=\"next\"");

        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([first])))
            .ReadVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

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
    [InlineData("https://registry.example.com", "https://token.example.net/token", false)]
    [InlineData("https://registry.example.com", "https://registry.example.com/token", true)]
    [InlineData("https://hub.docker.com", "https://auth.docker.io/token", true)]
    public async Task Docker_AuthenticatesOnlyWithTheRegistryOrDockerHubTokenService(string registryUri, string realm, bool allowed)
    {
        var responses = new Stub(allowed
            ? [BearerChallenge(realm), Answer(HttpStatusCode.OK, """{"token":"registry-token"}"""), Answer(HttpStatusCode.OK, """{"tags":["1.0.0"]}""")]
            : [BearerChallenge(realm)]);
        var feed = new ExternalFeed { FeedType = "Docker", FeedUri = registryUri, Username = "user", Password = "secret" };

        var listing = await new DockerPackageVersionStrategy(Factory(responses)).ReadVersionsAsync(feed, "web", default);

        listing.Completed.ShouldBe(allowed);
        if (allowed)
            responses.Requests[1].ShouldBe((new Uri(realm).Host, "Basic"));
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
        var listing = await new DockerPackageVersionStrategy(Factory(new Stub([Page()]))).ReadVersionsAsync(feed, "web", default);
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

    [Fact]
    public void FeedUriRedaction_RemovesEmbeddedCredentials()
    {
        var redacted = ExternalFeedProbeUri.Redact("https://robot:secret@charts.example.com/feed");

        redacted.ShouldNotContain("robot");
        redacted.ShouldNotContain("secret");
        redacted.ShouldContain("charts.example.com/feed");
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
    public async Task Helm_StrictModeToleratesNullOrEmptyChartEntries()
    {
        const string index = """
            entries:
              empty:
              missing:
                -
                - version: 1.0.0
            """;

        var empty = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "empty", CancellationToken.None);
        var missing = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "missing", CancellationToken.None);

        empty.Completed.ShouldBeTrue();
        empty.Versions.ShouldBeEmpty();
        missing.Completed.ShouldBeTrue();
        missing.Versions.ShouldBe(["1.0.0"]);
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
                .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
            var picker = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
                .ListVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

            strict.Completed.ShouldBeFalse();
            strict.Failure.ShouldContain("enumeration limit");
            strict.Failure.ShouldContain(PackageVersionEnumerationCap.MaxItemsEnvVar);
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
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var picker = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "entries: [1, 2]")])))
            .ListVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var empty = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "entries: []")])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        strict.Completed.ShouldBeFalse();
        strict.Failure.ShouldBe("Helm repository returned an invalid index.");
        picker.ShouldBeEmpty();
        empty.Completed.ShouldBeTrue();
        empty.Versions.ShouldBeEmpty();
    }

    [Fact]
    public void Helm_MaxIndexBytes_RejectsInvalidAndOutOfRangeValues()
    {
        var previous = System.Environment.GetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar);

        try
        {
            foreach (var invalid in new[] { "0", "-1", "abc", "" })
            {
                System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, invalid);
                HelmPackageVersionStrategy.ResolveMaxIndexBytes().ShouldBe(HelmPackageVersionStrategy.DefaultMaxIndexBytes);
            }

            System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, "1");
            HelmPackageVersionStrategy.ResolveMaxIndexBytes().ShouldBe(HelmPackageVersionStrategy.MinIndexBytes);

            System.Environment.SetEnvironmentVariable(
                HelmPackageVersionStrategy.MaxIndexBytesEnvVar,
                (HelmPackageVersionStrategy.MaxIndexBytesHardLimit + 1).ToString());
            HelmPackageVersionStrategy.ResolveMaxIndexBytes().ShouldBe(HelmPackageVersionStrategy.MaxIndexBytesHardLimit);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, previous);
        }
    }

    [Fact]
    public async Task Helm_ReadingHonoursTheCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, "entries:\n  web:\n    - version: 1.0.0\n")])))
                .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", cts.Token));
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
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var brokenEntry = await new HelmPackageVersionStrategy(Factory(new Stub(
                [Answer(HttpStatusCode.OK, "entries:\n  web:\n    - created: 2024-01-01\n")])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
        var twoDocuments = await new HelmPackageVersionStrategy(Factory(new Stub(
                [Answer(HttpStatusCode.OK, "entries:\n  web:\n    - version: 1.0.0\n---\nentries:\n  web:\n    - version: 2.0.0\n")])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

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

    // The byte cap is enforced on the bytes the parser actually reads, and an operator can raise it per deployment.
    [Fact]
    public async Task Helm_IndexOverTheConfiguredByteCap_FailsForTriggers_AndStaysEmptyForThePicker()
    {
        var index = "entries:\n  web:\n    - version: 1.0.0\n" + new string(' ', 4096);
        var previous = System.Environment.GetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar);
        System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, "1024");

        try
        {
            var strict = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
                .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);
            var picker = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
                .ListVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

            strict.Completed.ShouldBeFalse();
            strict.Failure.ShouldContain("too large");
            picker.ShouldBeEmpty();
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, previous);
        }
    }

    [Fact]
    public async Task Helm_RaisingTheConfiguredByteCap_AllowsTheSameIndex()
    {
        var index = "entries:\n  web:\n    - version: 1.0.0\n" + new string(' ', 4096);
        var previous = System.Environment.GetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar);
        System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, "8192");

        try
        {
            var strict = await new HelmPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, index)])))
                .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

            strict.Completed.ShouldBeTrue();
            strict.Versions.ShouldBe(["1.0.0"]);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, previous);
        }
    }

    // A chunked index has no Content-Length; the parser must still stream it.
    [Fact]
    public async Task Helm_IndexWithoutContentLength_StreamsAndParses()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnmeasuredContent("entries:\n  web:\n    - version: 2.0.0\n    - version: 1.0.0\n")
        };

        var listing = await new HelmPackageVersionStrategy(Factory(new Stub([response])))
            .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

        listing.Completed.ShouldBeTrue();
        listing.Versions.ShouldBe(["2.0.0", "1.0.0"]);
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

    // A tolerant listing keeps what was read; a strict listing must never present a bounded page as the whole answer.
    [Fact]
    public async Task Docker_ASinglePageOverTheCap_FailsForTriggers_AndKeepsTheFirstTagsForThePicker()
    {
        var page = Answer(HttpStatusCode.OK, """{"tags":["3.0.0","2.0.0","1.0.0"]}""");
        var previous = System.Environment.GetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar);
        System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, "2");

        try
        {
            var strict = await new DockerPackageVersionStrategy(Factory(new Stub([page])))
                .ReadVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);
            var picker = await new DockerPackageVersionStrategy(Factory(new Stub([Answer(HttpStatusCode.OK, """{"tags":["3.0.0","2.0.0","1.0.0"]}""")])))
                .ListVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

            strict.Completed.ShouldBeFalse();
            strict.Failure.ShouldContain(PackageVersionEnumerationCap.MaxItemsEnvVar);
            picker.ShouldBe(["3.0.0", "2.0.0"]);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, previous);
        }
    }

    [Fact]
    public async Task Docker_RaisingTheCap_AllowsACompleteStrictListing()
    {
        var page = Answer(HttpStatusCode.OK, """{"tags":["3.0.0","2.0.0","1.0.0"]}""");
        var previous = System.Environment.GetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar);
        System.Environment.SetEnvironmentVariable(PackageVersionEnumerationCap.MaxItemsEnvVar, "4");

        try
        {
            var strict = await new DockerPackageVersionStrategy(Factory(new Stub([page])))
                .ReadVersionsAsync(new ExternalFeed { FeedType = "Docker", FeedUri = "https://registry.example.com" }, "web", CancellationToken.None);

            strict.Completed.ShouldBeTrue();
            strict.Versions.ShouldBe(["3.0.0", "2.0.0", "1.0.0"]);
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
        var previous = System.Environment.GetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar);

        try
        {
            System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, "8192");
            var allowed = await new HelmPackageVersionStrategy(Factory(new Stub([Gzip(index)])))
                .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

            System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, "1024");
            var refused = await new HelmPackageVersionStrategy(Factory(new Stub([Gzip(index)])))
                .ReadVersionsAsync(new ExternalFeed { FeedUri = "https://charts.example.com" }, "web", CancellationToken.None);

            allowed.Completed.ShouldBeTrue();
            allowed.Versions.ShouldBe(["1.0.0"]);
            refused.Completed.ShouldBeFalse();
            refused.Failure.ShouldContain("too large");
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(HelmPackageVersionStrategy.MaxIndexBytesEnvVar, previous);
        }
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
