using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// High fidelity: PackageVersionRuleController's canonical and legacy routes over HTTP through the real API host (JWT and API-key
/// authentication, MVC conventions and filters, the Mediator pipeline with space membership, authorization and validation) on a TestServer
/// over a real, isolated Postgres database, with callers holding real built-in roles through teams. Rules belong to a feed, so the canonical
/// routes sit under it (<c>external-feeds/{feedId}/package-version-rules</c>); a feed of another space is not found.
/// </summary>
[Trait("Category", "E2E")]
public class PackageVersionRuleCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<PackageVersionRuleCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const int BuiltInFeedId = 1;
    private const int Missing = 987654;
    private const string Rules = "/api/v2/external-feeds/1/package-version-rules";

    private readonly ApiHostE2EFixture<PackageVersionRuleCanonicalRoutesE2ETests> _fixture;

    private PackageCaller _owner;
    private PackageCaller _viewer;

    public PackageVersionRuleCanonicalRoutesE2ETests(ApiHostE2EFixture<PackageVersionRuleCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await PackageCallers.InSpacesAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        _viewer = await PackageCallers.InSpacesAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(PackageCredential.Jwt)]
    [InlineData(PackageCredential.ApiKey)]
    public async Task SetThenRead_ThePackageIdInThePathRoundTrips_AndTheRouteFeedWins(PackageCredential credential)
    {
        var packageId = $"Acme.Web-{Guid.NewGuid():N}";

        var unset = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Rules}/{packageId}");
        var set = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Rules, new { feedId = Missing, packageId, versionTemplate = "4.2.{counter}" });
        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Rules}/{packageId}");
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/package-version-rules?feedId={BuiltInFeedId}&packageId={packageId}");

        unset.Data!["isDefault"]!.GetValue<bool>().ShouldBeTrue();
        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
        set.Data!["feedId"]!.GetValue<int>().ShouldBe(BuiltInFeedId);
        read.Data!["packageId"]!.GetValue<string>().ShouldBe(packageId);
        read.Data!["versionTemplate"]!.GetValue<string>().ShouldBe("4.2.{counter}");
        read.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(PackageCredential.Jwt)]
    [InlineData(PackageCredential.ApiKey)]
    public async Task List_PagesTheSameRulesTheLegacyListShows(PackageCredential credential)
    {
        foreach (var name in new[] { "Zeta.App", "Alpha.App", "Mid.App" }) await SetAsync(name);

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/package-version-rules/list?feedId={BuiltInFeedId}");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Rules}?take=500");
        var secondPage = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Rules}?skip=1&take=1");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.ToJsonString().ShouldBe(legacy.Data!["rules"]!.ToJsonString());
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["rules"]!.AsArray().Count);
        secondPage.Data!["items"]!.AsArray().Single()!.ToJsonString().ShouldBe(legacy.Data!["rules"]!.AsArray()[1]!.ToJsonString());
    }

    [Theory]
    [InlineData("GET", "/Acme.Web")]
    [InlineData("GET", "")]
    [InlineData("POST", "")]
    public async Task MissingFeed_IsNotFound(string method, string suffix)
    {
        var answer = await _owner.SendAsync(_fixture.Client, PackageCredential.Jwt, new HttpMethod(method), $"/api/v2/external-feeds/{Missing}/package-version-rules{suffix}", method == "POST" ? new { packageId = "Acme.Web", versionTemplate = "1.0.{counter}" } : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task FeedOfAnotherSpace_IsNotFound()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var foreign = new ExternalFeed { FeedType = "Helm", FeedUri = "http://127.0.0.1:9/", Name = $"foreign-{Guid.NewGuid():N}", Slug = $"foreign-{Guid.NewGuid():N}", SpaceId = spaceB, Properties = "{}", PackageAcquisitionLocationOptions = "[]" };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(foreign);
            await unitOfWork.SaveChangesAsync();
        });

        var answer = await _owner.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Get, $"/api/v2/external-feeds/{foreign.Id}/package-version-rules");

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
    }

    [Fact]
    public async Task InvalidTemplate_IsABadRequest()
    {
        var answer = await _owner.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, Rules, new { packageId = "Acme.Api", versionTemplate = "1.{nope}" });

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
    }

    [Theory]
    [InlineData(PackageCredential.Jwt)]
    [InlineData(PackageCredential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(PackageCredential credential)
    {
        var legacy = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/package-version-rules/set", new { feedId = BuiltInFeedId, packageId = "Acme.Web", versionTemplate = "9.0.{counter}" });
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, Rules, new { packageId = "Acme.Web", versionTemplate = "9.0.{counter}" });

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/package-version-rules?feedId=1&packageId=Acme.Web")]
    [InlineData("GET", "/api/package-version-rules/list?feedId=1")]
    [InlineData("POST", "/api/package-version-rules/set")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path)
    {
        var answer = await _owner.SendAsync(_fixture.Client, PackageCredential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796169600");
        answer.Header("Link").ShouldBe("</api/v2/external-feeds>; rel=\"successor-version\"");
    }

    private Task<PackageAnswer> SetAsync(string packageId) => _owner.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, Rules, new { packageId, versionTemplate = "1.0.{counter}" });
}
