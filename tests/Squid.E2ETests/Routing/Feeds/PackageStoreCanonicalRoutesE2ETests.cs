using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// High fidelity: PackageStoreController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication, MVC
/// conventions and filters, the Mediator pipeline with authorization and validation) on a TestServer over a real, isolated Postgres database
/// and real FileSystem stores in temporary folders, with a caller holding System Administrator and one holding only Space Owner. Package
/// stores are system-level: there is no space to isolate and no role scope to narrow them.
/// </summary>
[Trait("Category", "E2E")]
public class PackageStoreCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<PackageStoreCanonicalRoutesE2ETests>>, IAsyncLifetime, IDisposable
{
    private const string Base = "/api/v2/package-stores";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<PackageStoreCanonicalRoutesE2ETests> _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-e2e-canonical-stores-{Guid.NewGuid():N}");

    private PackageCaller _administrator;
    private PackageCaller _spaceOwner;

    public PackageStoreCanonicalRoutesE2ETests(ApiHostE2EFixture<PackageStoreCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _spaceOwner = await PackageCallers.InSpacesAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(PackageCredential.Jwt)]
    [InlineData(PackageCredential.ApiKey)]
    public async Task Create_Answers201_WithALocationThatReadsTheStore(PackageCredential credential)
    {
        var created = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Store("created"));
        var id = created.Data!["id"]!.GetValue<int>();

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);
        created.Header("Location").ShouldBe($"{Base}/{id}");

        var read = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Get, created.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK);
        read.Data!.ToJsonString().ShouldBe(created.Data!.ToJsonString());
    }

    [Theory]
    [InlineData(PackageCredential.Jwt, "GET", "")]
    [InlineData(PackageCredential.ApiKey, "GET", "")]
    [InlineData(PackageCredential.Jwt, "PUT", "")]
    [InlineData(PackageCredential.ApiKey, "PUT", "")]
    [InlineData(PackageCredential.Jwt, "DELETE", "")]
    [InlineData(PackageCredential.ApiKey, "DELETE", "")]
    [InlineData(PackageCredential.Jwt, "POST", "/default")]
    [InlineData(PackageCredential.Jwt, "POST", "/connection-tests")]
    public async Task MissingStore_IsNotFound(PackageCredential credential, string method, string suffix)
    {
        var answer = await _administrator.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}{suffix}", method is "PUT" or "POST" ? new { name = "missing" } : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Theory]
    [InlineData(PackageCredential.Jwt)]
    [InlineData(PackageCredential.ApiKey)]
    public async Task UpdateDefaultAndDelete_TheRouteIdWins_OverBodyAndQueryIds(PackageCredential credential)
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");
        var renamed = $"renamed-{Guid.NewGuid():N}"[..30];

        var updated = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}", new { id = bystander, name = renamed, properties = new { Root = Path.Combine(_root, "target") } });
        var defaulted = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Post, $"{Base}/{target}/default", new { id = bystander });

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["id"]!.GetValue<int>().ShouldBe(target);
        updated.Data!["name"]!.GetValue<string>().ShouldBe(renamed);
        defaulted.Data!["id"]!.GetValue<int>().ShouldBe(target);
        defaulted.Data!["isDefault"]!.GetValue<bool>().ShouldBeTrue();

        await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Post, $"{Base}/{PackageFiles.SeededStoreId}/default", "{}");

        var deleted = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{target}?id={bystander}");

        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{target}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{bystander}")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DeletingTheDefaultStore_AndReusingAName_AreConflicts()
    {
        var store = await CreateAsync("taken");
        var name = (await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Get, $"{Base}/{store}")).Data!["name"]!.GetValue<string>();

        var deleteDefault = await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Delete, $"{Base}/{PackageFiles.SeededStoreId}");
        var duplicate = await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, Base, new { name, kind = "FileSystem", properties = new { Root = _root } });

        deleteDefault.Status.ShouldBe(HttpStatusCode.Conflict, deleteDefault.Raw);
        duplicate.Status.ShouldBe(HttpStatusCode.Conflict, duplicate.Raw);
    }

    [Fact]
    public async Task UnknownKind_IsABadRequest()
    {
        var answer = await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, Base, new { name = "unknown", kind = "Nope" });

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
    }

    [Theory]
    [InlineData(PackageCredential.Jwt)]
    [InlineData(PackageCredential.ApiKey)]
    public async Task ListsAndProviders_PageWhatTheLegacyListsShow(PackageCredential credential)
    {
        await CreateAsync("listed");

        var legacy = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/package-stores/list");
        var canonical = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");
        var secondPage = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?skip=1&take=1");
        var legacyProviders = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/package-stores/providers");
        var providers = await _administrator.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/providers");

        canonical.Data!["items"]!.ToJsonString().ShouldBe(legacy.Data!.ToJsonString());
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!.AsArray().Count);
        secondPage.Data!["items"]!.AsArray().Single()!.ToJsonString().ShouldBe(legacy.Data!.AsArray()[1]!.ToJsonString());
        providers.Data!["items"]!.ToJsonString().ShouldBe(legacyProviders.Data!.ToJsonString());
        providers.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacyProviders.Data!.AsArray().Count);
    }

    [Fact]
    public async Task ConnectionTests_OfSavedAndUnsavedSettings_AnswerWhatTheLegacyRoutesAnswer()
    {
        var store = await CreateAsync("tested");
        var settings = new { kind = "FileSystem", properties = new { Root = Path.Combine(_root, "unsaved") } };

        var legacySaved = await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, "/api/package-stores/test", new { id = store });
        var saved = await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, $"{Base}/{store}/connection-tests", "{}");
        var legacyUnsaved = await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, "/api/package-stores/test-settings", settings);
        var unsaved = await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, $"{Base}/connection-tests", settings);

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);
        saved.Raw.ShouldBe(legacySaved.Raw);
        unsaved.Status.ShouldBe(HttpStatusCode.OK, unsaved.Raw);
        unsaved.Raw.ShouldBe(legacyUnsaved.Raw);
    }

    [Theory]
    [InlineData(PackageCredential.Jwt)]
    [InlineData(PackageCredential.ApiKey)]
    public async Task WithoutAdministerSystem_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(PackageCredential credential)
    {
        var legacy = await _spaceOwner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/package-stores/list");
        var canonical = await _spaceOwner.SendAsync(_fixture.Client, credential, HttpMethod.Get, Base);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(403);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/package-stores/list", "/api/v2/package-stores")]
    [InlineData("GET", "/api/package-stores/providers", "/api/v2/package-stores/providers")]
    [InlineData("GET", "/api/package-stores/1", "/api/v2/package-stores/1")]
    [InlineData("POST", "/api/package-stores/create", "/api/v2/package-stores")]
    [InlineData("POST", "/api/package-stores/update", "/api/v2/package-stores")]
    [InlineData("POST", "/api/package-stores/delete", "/api/v2/package-stores")]
    [InlineData("POST", "/api/package-stores/set-default", "/api/v2/package-stores")]
    [InlineData("POST", "/api/package-stores/test", "/api/v2/package-stores")]
    [InlineData("POST", "/api/package-stores/test-settings", "/api/v2/package-stores/connection-tests")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path, string successor)
    {
        var answer = await _spaceOwner.SendAsync(_fixture.Client, PackageCredential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796169600");
        answer.Header("Link").ShouldBe($"<{successor}>; rel=\"successor-version\"");
    }

    private object Store(string name) => new { name = $"{name}-{Guid.NewGuid():N}"[..30], kind = "FileSystem", properties = new { Root = Path.Combine(_root, name) } };

    private async Task<int> CreateAsync(string name) => (await _administrator.SendAsync(_fixture.Client, PackageCredential.Jwt, HttpMethod.Post, Base, Store(name))).Data!["id"]!.GetValue<int>();
}
