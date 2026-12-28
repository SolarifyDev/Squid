using System.IO.Compression;
using System.Net;
using System.Net.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Squid.Api.Routing;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.Storage.Providers.FileSystem;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// High fidelity: BuiltInPackageController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication, MVC
/// conventions and filters, the Mediator pipeline with space membership, authorization and validation) on a TestServer over a real, isolated
/// Postgres database and a real FileSystem package store, with callers holding real built-in roles through teams. Packages and versions are
/// addressed in the path, so ids and versions with dots, dashes and <c>+</c> are pushed and read back through it. The TestServer does not
/// enforce Kestrel's 30 MB default body limit, so the lifted limit of the canonical push is proved on the endpoint metadata Kestrel reads
/// (<see cref="IRequestSizeLimitMetadata"/>), next to a push larger than that limit streamed through the canonical route.
/// </summary>
[Trait("Category", "E2E")]
public class BuiltInPackageCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<BuiltInPackageCanonicalRoutesE2ETests>>, IClassFixture<BuiltInPackageCanonicalRoutesE2ETests.StoreRoot>, IAsyncLifetime
{
    private const string Base = "/api/v2/packages";
    private const string Version = "1.2.3-beta.1+build.5";
    private const string EncodedVersion = "1.2.3-beta.1%2Bbuild.5";
    private const long KestrelDefaultLimit = 30_000_000;

    private readonly ApiHostE2EFixture<BuiltInPackageCanonicalRoutesE2ETests> _fixture;
    private readonly StoreRoot _store;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;

    public BuiltInPackageCanonicalRoutesE2ETests(ApiHostE2EFixture<BuiltInPackageCanonicalRoutesE2ETests> fixture, StoreRoot store)
    {
        _fixture = fixture;
        _store = store;
    }

    public async Task InitializeAsync()
    {
        if (!_store.Configured) await PackageFiles.UseSeededStoreAtAsync(_fixture, _store.Path);

        _store.Configured = true;
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt, "Acme.Web")]
    [InlineData(Credential.ApiKey, "Acme.Web-Api")]
    public async Task Push_StoresTheVersionUnderThePathPackageId_AndThePathReadsItBack(Credential credential, string packageId)
    {
        var pushed = await PushAsync(credential, $"{Base}/{packageId}/versions?fileName=upload.zip&packageId=Spoofed&version={EncodedVersion}", PackageFiles.Zip(packageId));

        pushed.Status.ShouldBe(HttpStatusCode.OK, pushed.Raw);
        pushed.Data!["package"]!["packageId"]!.GetValue<string>().ShouldBe(packageId);
        pushed.Data!["package"]!["version"]!.GetValue<string>().ShouldBe(Version);

        foreach (var path in new[] { $"{Base}/{packageId}/versions/{Version}", $"{Base}/{packageId}/versions/{EncodedVersion}" })
        {
            var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, path);

            read.Status.ShouldBe(HttpStatusCode.OK, $"{path}: {read.Raw}");
            read.Data!["id"]!.GetValue<int>().ShouldBe(pushed.Data!["package"]!["id"]!.GetValue<int>());
            read.Data!["version"]!.GetValue<string>().ShouldBe(Version);
            read.Data!["sha256"]!.GetValue<string>().ShouldBe(pushed.Data!["package"]!["sha256"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Push_LargerThanKestrelsDefaultLimit_StreamsThroughTheCanonicalRoute()
    {
        var file = LargeZip(KestrelDefaultLimit + 1_000_000);

        var pushed = await PushAsync(Credential.Jwt, $"{Base}/Acme.Large/versions?fileName=Acme.Large.1.0.0.zip&version=1.0.0", file);

        pushed.Status.ShouldBe(HttpStatusCode.OK, pushed.Raw);
        pushed.Data!["package"]!["sizeBytes"]!.GetValue<long>().ShouldBe(file.Length);
    }

    [Fact]
    public void CanonicalPush_KeepsTheLiftedBodyLimit_AndRunsTheLegacyActionWithTheSameFilters()
    {
        var legacy = PushEndpoint("api/builtin-feed/packages/push");
        var canonical = PushEndpoint("api/v2/packages/{packageId}/versions");

        canonical.Metadata.GetMetadata<IRequestSizeLimitMetadata>().ShouldNotBeNull("Kestrel reads the body limit of an endpoint from IRequestSizeLimitMetadata");
        canonical.Metadata.GetMetadata<IRequestSizeLimitMetadata>()!.MaxRequestBodySize.ShouldBeNull("null lifts the limit, as [DisableRequestSizeLimit] does on the legacy route");
        legacy.Metadata.GetMetadata<IRequestSizeLimitMetadata>()!.MaxRequestBodySize.ShouldBeNull();
        ActionOf(canonical).MethodInfo.ShouldBe(ActionOf(legacy).MethodInfo, "the same action method reads Request.Body as a stream");
        ActionOf(canonical).FilterDescriptors.Select(f => f.Filter.GetType()).ShouldBe(ActionOf(legacy).FilterDescriptors.Select(f => f.Filter.GetType()), "no filter (such as one that buffers the body) is added on the canonical route");
    }

    // A 401 would tell the caller to sign in again, and the page signs them out for it.
    [Theory]
    [InlineData($"{Base}/Acme.Denied/versions?fileName=x.zip&version=1.0.0")]
    [InlineData("/api/builtin-feed/packages/push?packageId=Acme.Denied.Before&fileName=x.zip&version=1.0.0")]
    public async Task Push_ToAStoreSquidMayNotWriteTo_IsAFaultOfTheServer_InItsOwnWords(string path)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;     // root may write everywhere

        var staging = Directory.CreateDirectory(System.IO.Path.Combine(_store.Path, FileSystemBlobKey.StagingFolderName)).FullName;
        var before = File.GetUnixFileMode(staging);
        var file = PackageFiles.Zip($"denied {Guid.NewGuid():N}");

        File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try
        {
            var refused = await PushAsync(Credential.Jwt, path, file);

            refused.Code.ShouldBe(500, refused.Raw);
            refused.Raw.ShouldContain("Squid could not keep it: it has no right to write to the folder the file goes to.");
            refused.Raw.ShouldNotContain(System.IO.Path.GetFileName(_store.Path));
        }
        finally
        {
            File.SetUnixFileMode(staging, before);
        }

        (await PushAsync(Credential.Jwt, path, file)).Code.ShouldBe(200, "nothing was recorded, so the same version can be sent again");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Lists_PageWhatTheLegacyListsShow(Credential credential)
    {
        var packageId = $"Acme.Listed.{credential}";

        foreach (var version in new[] { "1.0.0", "2.0.0-rc.1", "1.10.0" }) await PushAsync(Credential.Jwt, $"{Base}/{packageId}/versions?fileName=x.zip&version={version}", PackageFiles.Zip(packageId + version));

        var legacyPackages = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/builtin-feed/packages?take=500");
        var packages = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");
        var legacyVersions = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/builtin-feed/packages/versions?packageId={packageId}");
        var versions = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{packageId}/versions");
        var secondVersion = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{packageId}/versions?skip=1&take=1");

        packages.Data!["items"]!.ToJsonString().ShouldBe(legacyPackages.Data!["packages"]!.ToJsonString());
        packages.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacyPackages.Data!["totalCount"]!.GetValue<int>());
        versions.Data!["items"]!.ToJsonString().ShouldBe(legacyVersions.Data!["versions"]!.ToJsonString());
        versions.Data!["totalCount"]!.GetValue<int>().ShouldBe(3);
        secondVersion.Data!["items"]!.AsArray().Single()!["version"]!.GetValue<string>().ShouldBe("1.10.0");
    }

    [Theory]
    [InlineData("GET", "/Acme.Web/versions/9.9.9")]
    [InlineData("DELETE", "/Acme.Web/versions/9.9.9")]
    [InlineData("GET", "/Acme.Web/versions/9.9.9/recipe-recommendations")]
    [InlineData("GET", "/Missing.Package/versions")]
    public async Task MissingPackageOrVersion_IsNotFound(string method, string path)
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), Base + path);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task Publish_AnswersTheDeploymentAndTask_ThenDeletingThePublishedVersionIsAConflict()
    {
        var environmentId = await PackageFiles.SeedPublishTargetAsync(_fixture, "web");

        await PushAsync(Credential.Jwt, $"{Base}/Acme.Site/versions?fileName=x.zip&version=3.0.0", PackageFiles.Zip("site"));

        var published = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Base}/Acme.Site/versions/3.0.0/publications", new { packageId = "Spoofed", version = "9.9.9", environmentId, targetRoles = new[] { "web" }, inputs = new { hostPort = "8088" } });
        var deleted = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Delete, $"{Base}/Acme.Site/versions/3.0.0");

        published.Status.ShouldBe(HttpStatusCode.OK, published.Raw);
        published.Data!["deploymentId"]!.GetValue<int>().ShouldBeGreaterThan(0);
        published.Data!["taskId"]!.GetValue<int>().ShouldBeGreaterThan(0);
        published.Data!["releaseId"]!.GetValue<int>().ShouldBeGreaterThan(0);
        deleted.Status.ShouldBe(HttpStatusCode.Conflict, deleted.Raw);
        (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/Acme.Site/versions/3.0.0")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task EphemeralVersion_IsPushedAndDeletedThroughThePath()
    {
        var pushed = await PushAsync(Credential.Jwt, $"{Base}/Acme.Ephemeral/versions?fileName=x.zip&version=1.0.0&deleteAfterDeploy=true", PackageFiles.Zip("ephemeral"));
        var deleted = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/Acme.Ephemeral/versions/1.0.0");
        var again = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Base}/Acme.Ephemeral/versions/1.0.0");

        pushed.Data!["package"]!["deleteAfterDeploy"]!.GetValue<bool>().ShouldBeTrue();
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        deleted.Data!["deleted"]!.GetValue<bool>().ShouldBeTrue();
        again.Status.ShouldBe(HttpStatusCode.NotFound, again.Raw);
    }

    [Fact]
    public async Task RetentionAndSummary_AnswerWhatTheLegacyRoutesAnswer()
    {
        var set = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/retention-policy", new { keepForever = false, days = 45 });
        var invalid = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/retention-policy", new { keepForever = false });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
        set.Data!["days"]!.GetValue<int>().ShouldBe(45);
        invalid.Status.ShouldBe(HttpStatusCode.BadRequest, invalid.Raw);

        foreach (var (legacy, canonical) in new[] { ("/api/builtin-feed/retention", "/retention-policy"), ("/api/builtin-feed/retention/preview?days=1", "/retention-policy/preview?days=1"), ("/api/builtin-feed/summary", "/summary") })
        {
            var legacyAnswer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, legacy);
            var canonicalAnswer = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, Base + canonical);

            canonicalAnswer.Status.ShouldBe(HttpStatusCode.OK, canonicalAnswer.Raw);
            canonicalAnswer.Raw.ShouldBe(legacyAnswer.Raw, canonical);
        }
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential)
    {
        var legacy = await _viewer.SendContentAsync(_fixture.Client, credential, HttpMethod.Post, "/api/builtin-feed/packages/push?fileName=Acme.Denied.1.0.0.zip", new ByteArrayContent(PackageFiles.Zip("denied")));
        var canonical = await _viewer.SendContentAsync(_fixture.Client, credential, HttpMethod.Post, $"{Base}/Acme.Denied/versions?fileName=x.zip&version=1.0.0", new ByteArrayContent(PackageFiles.Zip("denied")));

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpacesPackages()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1, spaceB);

        await _fixture.Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(spaceB, CancellationToken.None));
        await caller.SendContentAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/Iso.SpaceA/versions?fileName=x.zip&version=1.0.0", new ByteArrayContent(PackageFiles.Zip("a")), 1);
        await caller.SendContentAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/Iso.SpaceB/versions?fileName=x.zip&version=1.0.0", new ByteArrayContent(PackageFiles.Zip("b")), spaceB);

        var inA = await PackageIdsAsync(caller, 1);
        var inB = await PackageIdsAsync(caller, spaceB);

        inA.ShouldContain("Iso.SpaceA");
        inA.ShouldNotContain("Iso.SpaceB");
        inB.ShouldBe(["Iso.SpaceB"]);
        (await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/Iso.SpaceA/versions/1.0.0", spaceId: spaceB)).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("POST", "/api/builtin-feed/packages/push", "/api/v2/packages")]
    [InlineData("GET", "/api/builtin-feed/packages", "/api/v2/packages")]
    [InlineData("GET", "/api/builtin-feed/packages/versions", "/api/v2/packages")]
    [InlineData("GET", "/api/builtin-feed/packages/version", "/api/v2/packages")]
    [InlineData("GET", "/api/builtin-feed/packages/version/recipes", "/api/v2/packages")]
    [InlineData("POST", "/api/builtin-feed/packages/publish", "/api/v2/packages")]
    [InlineData("POST", "/api/builtin-feed/packages/version/delete", "/api/v2/packages")]
    [InlineData("GET", "/api/builtin-feed/retention", "/api/v2/packages/retention-policy")]
    [InlineData("POST", "/api/builtin-feed/retention", "/api/v2/packages/retention-policy")]
    [InlineData("GET", "/api/builtin-feed/retention/preview", "/api/v2/packages/retention-policy/preview")]
    [InlineData("GET", "/api/builtin-feed/summary", "/api/v2/packages/summary")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path, string successor)
    {
        var answer = await _viewer.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796169600");
        answer.Header("Link").ShouldBe($"<{successor}>; rel=\"successor-version\"");
    }

    private Task<RoutingAnswer> PushAsync(Credential credential, string path, byte[] file) => _owner.SendContentAsync(_fixture.Client, credential, HttpMethod.Post, path, new ByteArrayContent(file));

    private async Task<List<string>> PackageIdsAsync(RoutingCaller caller, int spaceId)
    {
        var answer = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=500", spaceId: spaceId);

        return answer.Data!["items"]!.AsArray().Select(p => p!["packageId"]!.GetValue<string>()).ToList();
    }

    private RouteEndpoint PushEndpoint(string template) => _fixture.ControllerEndpoints().Single(e => e.RoutePattern.RawText == template && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(HttpMethods.Post));

    private static ControllerActionDescriptor ActionOf(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()!;

    // An uncompressed entry of random bytes, so the archive is as large as asked whatever compression would make of it.
    private static byte[] LargeZip(long size)
    {
        var content = new byte[size];

        Random.Shared.NextBytes(content);

        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("site/dist/app.bin", CompressionLevel.NoCompression).Open();

            entry.Write(content);
        }

        return buffer.ToArray();
    }

    /// <summary>The folder the seeded default store keeps this class's pushes in; set once, removed when the class is done.</summary>
    public sealed class StoreRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"squid-e2e-canonical-builtin-{Guid.NewGuid():N}");

        public bool Configured { get; set; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
