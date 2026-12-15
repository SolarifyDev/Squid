using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// High fidelity: every legacy route of PackageStoreController over HTTP through the real API host on a fresh, isolated Postgres database and
/// real FileSystem stores in fixed folders — reads, creates, a name conflict, an unknown kind, updates, connection tests of saved and unsaved
/// settings, default changes, deletes (default refused, done, missing), and a caller without <c>AdministerSystem</c> — compared with what the
/// unmodified controller on main answered to the same script (captured once and pinned here). Only the deprecation headers a migration adds,
/// the per-request <c>X-Correlation-ID</c> value and write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class PackageStoreLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<PackageStoreLegacyResponsesPinnedE2ETests>>, IDisposable
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";
    private const string SeededRoot = "/tmp/squid-e2e-pinned-store-seeded";
    private const string SecondRoot = "/tmp/squid-e2e-pinned-store-second";

    private readonly ApiHostE2EFixture<PackageStoreLegacyResponsesPinnedE2ETests> _fixture;

    public PackageStoreLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<PackageStoreLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        foreach (var root in new[] { SeededRoot, SecondRoot }.Where(Directory.Exists)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        await PackageFiles.UseSeededStoreAtAsync(_fixture, SeededRoot);

        if (Directory.Exists(SecondRoot)) Directory.Delete(SecondRoot, recursive: true);

        var administrator = await PackageCallers.AdministratorAsync(_fixture);
        var spaceOwner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        await LegacyResponsePins.AssertAsync(_fixture.Client, administrator.Jwt, 1, AdministratorScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, spaceOwner.Jwt, 1, SpaceOwnerScript());
    }

    private static IEnumerable<LegacyPin> AdministratorScript()
    {
        yield return new LegacyPin("GET", "/api/package-stores/list", null, Ok + """ {"data":[{"id":1,"name":"Local disk","kind":"FileSystem","properties":{"Root":"/tmp/squid-e2e-pinned-store-seeded"},"secretHasValue":{},"isDefault":true,"location":"/tmp/squid-e2e-pinned-store-seeded","lastTestedDate":null,"lastTestSucceeded":null,"lastTestMessage":null,"warnings":[],"createdDate":"<timestamp>","lastModifiedDate":"<timestamp>","lastModifiedBy":8888}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        // The Database provider (#836) was added to this answer deliberately: a new array element, nothing else changed.
        yield return new LegacyPin("GET", "/api/package-stores/providers", null, Ok + """ {"data":[{"kind":"FileSystem","displayName":"Local disk","description":"Keeps packages as files in a folder on the server.","fields":[{"key":"Root","label":"Root folder","kind":"Path","required":false,"isLocation":true,"default":null,"placeholder":"Leave empty to use the data directory","helpText":"Leave empty to keep packages in the \"packages\" folder of the data directory (or beside the application when there is none). In a container the folder must be on a mounted volume, or packages are lost when the container is recreated.","options":[],"boundTo":[]}]},{"kind":"Database","displayName":"Squid database","description":"Keeps packages in the Squid database, so they survive a release and are shared by every replica with no volume to mount. Packages count toward the database size and its backups.","fields":[{"key":"Namespace","label":"Namespace","kind":"Text","required":false,"isLocation":true,"default":null,"placeholder":"Leave empty unless this is a second database store","helpText":"Keeps the packages of this store apart from those of another database store in the same database. It cannot be changed while the store holds packages.","options":[],"boundTo":[]}]}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-stores/1", null, Ok + """ {"data":{"id":1,"name":"Local disk","kind":"FileSystem","properties":{"Root":"/tmp/squid-e2e-pinned-store-seeded"},"secretHasValue":{},"isDefault":true,"location":"/tmp/squid-e2e-pinned-store-seeded","lastTestedDate":null,"lastTestSucceeded":null,"lastTestMessage":null,"warnings":[],"createdDate":"<timestamp>","lastModifiedDate":"<timestamp>","lastModifiedBy":8888},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-stores/987654", null, Ok + """ {"msg":"Package store 987654 was not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/create", $"{{\"name\":\"Second\",\"kind\":\"FileSystem\",\"properties\":{{\"Root\":\"{SecondRoot}\"}}}}", Ok + """ {"data":{"id":2,"name":"Second","kind":"FileSystem","properties":{"Root":"/tmp/squid-e2e-pinned-store-second"},"secretHasValue":{},"isDefault":false,"location":"/tmp/squid-e2e-pinned-store-second","lastTestedDate":null,"lastTestSucceeded":null,"lastTestMessage":null,"warnings":[],"createdDate":"<timestamp>","lastModifiedDate":"<timestamp>","lastModifiedBy":3},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/create", $"{{\"name\":\"second\",\"kind\":\"FileSystem\",\"properties\":{{\"Root\":\"{SecondRoot}\"}}}}", Ok + """ {"msg":"A package store named \"second\" already exists","code":409,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/create", "{\"name\":\"Unknown\",\"kind\":\"Nope\"}", Ok + """ {"msg":"No package store provider is registered for kind \"Nope\"","code":400,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/update", $"{{\"id\":2,\"name\":\"Second renamed\",\"properties\":{{\"Root\":\"{SecondRoot}\"}}}}", Ok + """ {"data":{"id":2,"name":"Second renamed","kind":"FileSystem","properties":{"Root":"/tmp/squid-e2e-pinned-store-second"},"secretHasValue":{},"isDefault":false,"location":"/tmp/squid-e2e-pinned-store-second","lastTestedDate":null,"lastTestSucceeded":null,"lastTestMessage":null,"warnings":[],"createdDate":"<timestamp>","lastModifiedDate":"<timestamp>","lastModifiedBy":3},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/update", "{\"id\":987654,\"name\":\"missing\"}", Ok + """ {"msg":"Package store 987654 was not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/test", "{\"id\":2}", Ok + """ {"data":{"success":true,"message":"Folder does not exist yet; it will be created when the first package is stored. A probe file could be written and removed there. Folder: /tmp/squid-e2e-pinned-store-second","warnings":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/test", "{\"id\":987654}", Ok + """ {"msg":"Package store 987654 was not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/test-settings", $"{{\"kind\":\"FileSystem\",\"properties\":{{\"Root\":\"{SecondRoot}\"}}}}", Ok + """ {"data":{"success":true,"message":"Folder does not exist yet; it will be created when the first package is stored. A probe file could be written and removed there. Folder: /tmp/squid-e2e-pinned-store-second","warnings":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/test-settings", "{\"kind\":\"Nope\"}", Ok + """ {"msg":"No package store provider is registered for kind \"Nope\"","code":400,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/set-default", "{\"id\":2}", Ok + """ {"data":{"id":2,"name":"Second renamed","kind":"FileSystem","properties":{"Root":"/tmp/squid-e2e-pinned-store-second"},"secretHasValue":{},"isDefault":true,"location":"/tmp/squid-e2e-pinned-store-second","lastTestedDate":"<timestamp>","lastTestSucceeded":true,"lastTestMessage":"Folder does not exist yet; it will be created when the first package is stored. A probe file could be written and removed there. Folder: /tmp/squid-e2e-pinned-store-second","warnings":[],"createdDate":"<timestamp>","lastModifiedDate":"<timestamp>","lastModifiedBy":3},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/delete", "{\"id\":2}", Ok + """ {"msg":"Package store 2 is the default store and cannot be deleted; make another store the default first","code":409,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/set-default", "{\"id\":1}", Ok + """ {"data":{"id":1,"name":"Local disk","kind":"FileSystem","properties":{"Root":"/tmp/squid-e2e-pinned-store-seeded"},"secretHasValue":{},"isDefault":true,"location":"/tmp/squid-e2e-pinned-store-seeded","lastTestedDate":null,"lastTestSucceeded":null,"lastTestMessage":null,"warnings":[],"createdDate":"<timestamp>","lastModifiedDate":"<timestamp>","lastModifiedBy":3},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/set-default", "{\"id\":987654}", Ok + """ {"msg":"Package store 987654 was not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/delete", "{\"id\":2}", Ok + """ {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/delete", "{\"id\":2}", Ok + """ {"msg":"Package store 2 was not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-stores/list", null, Ok + """ {"data":[{"id":1,"name":"Local disk","kind":"FileSystem","properties":{"Root":"/tmp/squid-e2e-pinned-store-seeded"},"secretHasValue":{},"isDefault":true,"location":"/tmp/squid-e2e-pinned-store-seeded","lastTestedDate":null,"lastTestSucceeded":null,"lastTestMessage":null,"warnings":[],"createdDate":"<timestamp>","lastModifiedDate":"<timestamp>","lastModifiedBy":3}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> SpaceOwnerScript()
    {
        yield return new LegacyPin("GET", "/api/package-stores/list", null, Ok + """ {"msg":"Permission denied: AdministerSystem. No roles match the requested space context Missing permission 'AdministerSystem'. Built-in roles that grant it: System Administrator. Assign one of these roles to the API key user, or add 'AdministerSystem' to their existing role.","code":403,"missingPermission":"AdministerSystem","suggestedRoles":["System Administrator"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-stores/create", "{\"name\":\"denied\",\"kind\":\"FileSystem\"}", Ok + """ {"msg":"Permission denied: AdministerSystem. No roles match the requested space context Missing permission 'AdministerSystem'. Built-in roles that grant it: System Administrator. Assign one of these roles to the API key user, or add 'AdministerSystem' to their existing role.","code":403,"missingPermission":"AdministerSystem","suggestedRoles":["System Administrator"],"errorKind":null,"fieldErrors":null}""");
    }
}
