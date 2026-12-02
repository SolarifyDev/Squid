using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// High fidelity: every legacy route of BuiltInPackageController over HTTP through the real API host on a fresh, isolated Postgres database and
/// a real FileSystem package store in a fixed folder — pushes (new, deduplicated, existing version, empty, ephemeral), reads, recipes,
/// retention, a real publish, deletes (done, missing, selected by a release), permission denials — compared with what the unmodified
/// controller on main answered to the same script (captured once and pinned here). Only the deprecation headers a migration adds, the
/// per-request <c>X-Correlation-ID</c> value and write-time timestamps may differ (<see cref="PackagePins"/>). Validation failures are left out:
/// their messages follow the host's culture.
/// </summary>
[Trait("Category", "E2E")]
public class BuiltInPackageLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<BuiltInPackageLegacyResponsesPinnedE2ETests>>, IDisposable
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";
    private const string StoreRoot = "/tmp/squid-e2e-pinned-builtin-store";
    private const string Version = "1.2.3-beta.1%2Bbuild.5";

    private readonly ApiHostE2EFixture<BuiltInPackageLegacyResponsesPinnedE2ETests> _fixture;

    public BuiltInPackageLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<BuiltInPackageLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        if (Directory.Exists(StoreRoot)) Directory.Delete(StoreRoot, recursive: true);
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        await PackageFiles.UseSeededStoreAtAsync(_fixture, StoreRoot);

        var environmentId = await PackageFiles.SeedPublishTargetAsync(_fixture, "web");
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        var viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);

        await PackagePins.AssertAsync(_fixture.Client, owner.Jwt, 1, OwnerScript(environmentId));
        await PackagePins.AssertAsync(_fixture.Client, viewer.Jwt, 1, ViewerScript());
    }

    private static IEnumerable<PackagePin> OwnerScript(int environmentId)
    {
        yield return PackagePin.Request("GET", "/api/builtin-feed/summary", null, Ok + """ {"data":{"feedId":1,"packageCount":0,"versionCount":0,"totalSizeBytes":0,"storeId":1,"storeName":"Local disk","storeLocation":"/tmp/squid-e2e-pinned-builtin-store","storeWarnings":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages", null, Ok + """ {"data":{"feedId":1,"packages":[],"totalCount":0},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Push($"/api/builtin-feed/packages/push?fileName=Acme.Web.zip&packageId=Acme.Web&version={Version}", PackageFiles.Zip("one"), Ok + """ {"data":{"package":{"id":1,"feedId":1,"packageId":"Acme.Web","version":"1.2.3-beta.1+build.5","fileExtension":".zip","sizeBytes":150,"sha256":"6a8cc956bc08e329b426e054925c79c81b5c56e39173fbe5ca9b8c9bb0c9bcf3","publishedDate":"<timestamp>","publishedBy":3,"source":"api","deleteAfterDeploy":false,"blobDeletedDate":null,"facts":{"values":{"archive.root":"site","archive.wrapped":"true","files.count":"1","marker.index-html":"true","marker.index-html.dir":"dist"}},"usedByReleaseCount":0,"usedBy":[]},"deduplicated":false,"replaced":false,"restored":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Push($"/api/builtin-feed/packages/push?fileName=Acme.Web.zip&packageId=Acme.Web&version={Version}", PackageFiles.Zip("one"), Ok + """ {"data":{"package":{"id":1,"feedId":1,"packageId":"Acme.Web","version":"1.2.3-beta.1+build.5","fileExtension":".zip","sizeBytes":150,"sha256":"6a8cc956bc08e329b426e054925c79c81b5c56e39173fbe5ca9b8c9bb0c9bcf3","publishedDate":"<timestamp>","publishedBy":3,"source":"api","deleteAfterDeploy":false,"blobDeletedDate":null,"facts":{"values":{"archive.root":"site","archive.wrapped":"true","files.count":"1","marker.index-html":"true","marker.index-html.dir":"dist"}},"usedByReleaseCount":0,"usedBy":[]},"deduplicated":true,"replaced":false,"restored":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Push("/api/builtin-feed/packages/push?fileName=Acme.Web.2.0.0.zip", PackageFiles.Zip("two"), Ok + """ {"data":{"package":{"id":2,"feedId":1,"packageId":"Acme.Web","version":"2.0.0","fileExtension":".zip","sizeBytes":150,"sha256":"33103c8bd1f52ec99726da37374999f207d172152ca509ae8047d49f1378d715","publishedDate":"<timestamp>","publishedBy":3,"source":"api","deleteAfterDeploy":false,"blobDeletedDate":null,"facts":{"values":{"archive.root":"site","archive.wrapped":"true","files.count":"1","marker.index-html":"true","marker.index-html.dir":"dist"}},"usedByReleaseCount":0,"usedBy":[]},"deduplicated":false,"replaced":false,"restored":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Push("/api/builtin-feed/packages/push?fileName=Acme.Web.2.0.0.zip", PackageFiles.Zip("three"), Ok + """ {"msg":"Version 2.0.0 of package 'Acme.Web' already exists in the built-in feed; push it again with replace=true to overwrite it, or choose another version","code":409,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Push("/api/builtin-feed/packages/push?fileName=Acme.Api.1.0.0.zip", null, Ok + """ {"msg":"The upload is empty; send a .zip or .tar.gz file","code":400,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Push("/api/builtin-feed/packages/push?fileName=Acme.Api.1.0.0.zip&deleteAfterDeploy=true", PackageFiles.Zip("api"), Ok + """ {"data":{"package":{"id":3,"feedId":1,"packageId":"Acme.Api","version":"1.0.0","fileExtension":".zip","sizeBytes":150,"sha256":"47bd3c2afafe4a0646ecc4c537d4343b668b30d5486f0092a996d16b8c5a79aa","publishedDate":"<timestamp>","publishedBy":3,"source":"api","deleteAfterDeploy":true,"blobDeletedDate":null,"facts":{"values":{"archive.root":"site","archive.wrapped":"true","files.count":"1","marker.index-html":"true","marker.index-html.dir":"dist"}},"usedByReleaseCount":0,"usedBy":[]},"deduplicated":false,"replaced":false,"restored":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages?filter=web&take=1", null, Ok + """ {"data":{"feedId":1,"packages":[{"packageId":"Acme.Web","versionCount":2,"lastPublishedDate":"<timestamp>","highestVersion":"2.0.0","totalSizeBytes":300}],"totalCount":1},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages?skip=1", null, Ok + """ {"data":{"feedId":1,"packages":[{"packageId":"Acme.Web","versionCount":2,"lastPublishedDate":"<timestamp>","highestVersion":"2.0.0","totalSizeBytes":300}],"totalCount":2},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages/versions?packageId=Acme.Web", null, Ok + """ {"data":{"versions":[{"id":2,"feedId":1,"packageId":"Acme.Web","version":"2.0.0","fileExtension":".zip","sizeBytes":150,"sha256":"33103c8bd1f52ec99726da37374999f207d172152ca509ae8047d49f1378d715","publishedDate":"<timestamp>","publishedBy":3,"source":"api","deleteAfterDeploy":false,"blobDeletedDate":null,"facts":null,"usedByReleaseCount":0,"usedBy":[]},{"id":1,"feedId":1,"packageId":"Acme.Web","version":"1.2.3-beta.1+build.5","fileExtension":".zip","sizeBytes":150,"sha256":"6a8cc956bc08e329b426e054925c79c81b5c56e39173fbe5ca9b8c9bb0c9bcf3","publishedDate":"<timestamp>","publishedBy":3,"source":"api","deleteAfterDeploy":false,"blobDeletedDate":null,"facts":null,"usedByReleaseCount":0,"usedBy":[]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages/versions?packageId=Missing", null, Ok + """ {"msg":"The built-in feed 1 has no package 'Missing'","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", $"/api/builtin-feed/packages/version?packageId=Acme.Web&version={Version}", null, Ok + """ {"data":{"id":1,"feedId":1,"packageId":"Acme.Web","version":"1.2.3-beta.1+build.5","fileExtension":".zip","sizeBytes":150,"sha256":"6a8cc956bc08e329b426e054925c79c81b5c56e39173fbe5ca9b8c9bb0c9bcf3","publishedDate":"<timestamp>","publishedBy":3,"source":"api","deleteAfterDeploy":false,"blobDeletedDate":null,"facts":{"values":{"archive.root":"site","archive.wrapped":"true","files.count":"1","marker.index-html":"true","marker.index-html.dir":"dist"}},"usedByReleaseCount":0,"usedBy":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages/version?packageId=Acme.Web&version=9.9.9", null, Ok + """ {"msg":"The built-in feed 1 has no version '9.9.9' of package 'Acme.Web'","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages/version/recipes?packageId=Acme.Web&version=2.0.0", null, Ok + """ {"data":{"inspected":true,"facts":{"values":{"archive.root":"site","archive.wrapped":"true","files.count":"1","marker.index-html":"true","marker.index-html.dir":"dist"}},"selection":{"candidates":[{"kind":"static-site","score":70,"reasons":["The package has an index.html in 'dist'"]}],"requestedKind":null,"unknownRecipe":null,"validKinds":["dockerfile","static-site"]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages/version/recipes?packageId=Acme.Web&version=9.9.9", null, Ok + """ {"msg":"The built-in feed 1 has no version '9.9.9' of package 'Acme.Web'","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("POST", "/api/builtin-feed/packages/publish", $"{{\"packageId\":\"Acme.Web\",\"version\":\"2.0.0\",\"environmentId\":{environmentId},\"targetRoles\":[\"web\"],\"inputs\":{{\"hostPort\":\"8088\"}}}}", Ok + """ {"data":{"projectId":1,"projectCreated":true,"processUpdated":false,"recipeKind":"static-site","releaseId":1,"deploymentId":1,"taskId":1},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("POST", "/api/builtin-feed/packages/publish", $"{{\"packageId\":\"Acme.Web\",\"version\":\"9.9.9\",\"environmentId\":{environmentId},\"targetRoles\":[\"web\"]}}", Ok + """ {"msg":"The built-in feed 1 has no version '9.9.9' of package 'Acme.Web'","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("POST", "/api/builtin-feed/packages/version/delete", "{\"packageId\":\"Acme.Web\",\"version\":\"2.0.0\"}", Ok + """ {"msg":"Version 2.0.0 of package 'Acme.Web' is selected by a release and cannot be replaced; push a new version instead","code":409,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("POST", "/api/builtin-feed/packages/version/delete", "{\"packageId\":\"Acme.Web\",\"version\":\"1.2.3-beta.1+build.5\"}", Ok + """ {"data":{"deleted":true},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("POST", "/api/builtin-feed/packages/version/delete", "{\"packageId\":\"Acme.Web\",\"version\":\"1.2.3-beta.1+build.5\"}", Ok + """ {"msg":"The built-in feed 1 has no version '1.2.3-beta.1+build.5' of package 'Acme.Web'","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/retention", null, Ok + """ {"data":{"keepForever":true,"days":null,"lastRunDate":null,"lastRunDeletedCount":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("POST", "/api/builtin-feed/retention", "{\"keepForever\":false,\"days\":30}", Ok + """ {"data":{"keepForever":false,"days":30,"lastRunDate":null,"lastRunDeletedCount":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/retention", null, Ok + """ {"data":{"keepForever":false,"days":30,"lastRunDate":null,"lastRunDeletedCount":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/retention/preview?days=1", null, Ok + """ {"data":{"versionCount":0,"sizeBytes":0,"packageCount":0},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/summary", null, Ok + """ {"data":{"feedId":1,"packageCount":2,"versionCount":2,"totalSizeBytes":300,"storeId":1,"storeName":"Local disk","storeLocation":"/tmp/squid-e2e-pinned-builtin-store","storeWarnings":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<PackagePin> ViewerScript()
    {
        yield return PackagePin.Push("/api/builtin-feed/packages/push?fileName=Acme.Web.3.0.0.zip", PackageFiles.Zip("denied"), Ok + """ {"msg":"Permission denied: FeedEdit. Permission FeedEdit not granted to user Missing permission 'FeedEdit'. Built-in roles that grant it: Space Owner, Agent Publisher. Assign one of these roles to the API key user, or add 'FeedEdit' to their existing role.","code":403,"missingPermission":"FeedEdit","suggestedRoles":["Space Owner","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("POST", "/api/builtin-feed/packages/version/delete", "{\"packageId\":\"Acme.Web\",\"version\":\"2.0.0\"}", Ok + """ {"msg":"Permission denied: FeedEdit. Permission FeedEdit not granted to user Missing permission 'FeedEdit'. Built-in roles that grant it: Space Owner, Agent Publisher. Assign one of these roles to the API key user, or add 'FeedEdit' to their existing role.","code":403,"missingPermission":"FeedEdit","suggestedRoles":["Space Owner","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("POST", "/api/builtin-feed/retention", "{\"keepForever\":true}", Ok + """ {"msg":"Permission denied: FeedEdit. Permission FeedEdit not granted to user Missing permission 'FeedEdit'. Built-in roles that grant it: Space Owner, Agent Publisher. Assign one of these roles to the API key user, or add 'FeedEdit' to their existing role.","code":403,"missingPermission":"FeedEdit","suggestedRoles":["Space Owner","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return PackagePin.Request("GET", "/api/builtin-feed/packages", null, Ok + """ {"data":{"feedId":1,"packages":[{"packageId":"Acme.Api","versionCount":1,"lastPublishedDate":"<timestamp>","highestVersion":"1.0.0","totalSizeBytes":150},{"packageId":"Acme.Web","versionCount":1,"lastPublishedDate":"<timestamp>","highestVersion":"2.0.0","totalSizeBytes":150}],"totalCount":2},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
