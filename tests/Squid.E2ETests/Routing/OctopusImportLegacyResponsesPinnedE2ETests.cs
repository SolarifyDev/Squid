using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the legacy routes of OctopusImportController that need no archive or reachable Octopus server, over HTTP through the real API
/// host on a fresh, isolated Postgres database — an empty session list, every session route for a session that does not exist, invalid server
/// requests, a permission denial — compared with what the unmodified controller on main answered (captured once and pinned here). Uploads are
/// compared with their canonical twin by the canonical-route class. Only the deprecation headers a migration adds and the per-request
/// X-Correlation-ID value may differ.
/// </summary>
[Trait("Category", "E2E")]
public class OctopusImportLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<OctopusImportLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<OctopusImportLegacyResponsesPinnedE2ETests> _fixture;

    public OctopusImportLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<OctopusImportLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, "pinned-admin");
        var person = await IdentityTestUsers.CreatePersonAsync(_fixture, "pinned-person");

        await LegacyResponsePins.AssertAsync(_fixture.Client, admin.Jwt, 1, AdministratorScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, person.Jwt, 1, PersonScript());
    }

    private static IEnumerable<LegacyPin> AdministratorScript()
    {
        yield return new LegacyPin("GET", "/api/octopus-import/sessions", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/octopus-import/6d1f3c4e-0000-4000-8000-000000000001/status", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Octopus import session '6d1f3c4e-0000-4000-8000-000000000001' was not found.","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":"SessionNotFound","fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/octopus-import/6d1f3c4e-0000-4000-8000-000000000001/preview", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Octopus import session '6d1f3c4e-0000-4000-8000-000000000001' was not found.","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":"SessionNotFound","fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/octopus-import/6d1f3c4e-0000-4000-8000-000000000001/extract", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Octopus import session '6d1f3c4e-0000-4000-8000-000000000001' was not found.","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":"SessionNotFound","fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/octopus-import/6d1f3c4e-0000-4000-8000-000000000001/validate", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Octopus import session '6d1f3c4e-0000-4000-8000-000000000001' was not found.","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":"SessionNotFound","fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/octopus-import/6d1f3c4e-0000-4000-8000-000000000001/confirm", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Octopus import session '6d1f3c4e-0000-4000-8000-000000000001' was not found.","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":"SessionNotFound","fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/octopus-import/6d1f3c4e-0000-4000-8000-000000000001/projects", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Octopus import session '6d1f3c4e-0000-4000-8000-000000000001' was not found.","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":"SessionNotFound","fieldErrors":null}""");
        yield return new LegacyPin("PUT", "/api/octopus-import/6d1f3c4e-0000-4000-8000-000000000001/projects/selection", "{\"projectIds\":[\"Projects-1\"]}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Octopus import session '6d1f3c4e-0000-4000-8000-000000000001' was not found.","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":"SessionNotFound","fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/octopus-import/6d1f3c4e-0000-4000-8000-000000000001/history/fetch", "{\"serverUrl\":\"not-a-url\",\"apiKey\":\"short\",\"octopusSpaceId\":\"Spaces-1\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Octopus import session '6d1f3c4e-0000-4000-8000-000000000001' was not found.","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":"SessionNotFound","fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> PersonScript()
    {
        yield return new LegacyPin("GET", "/api/octopus-import/sessions", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"User 4 attempted to access SpaceId=1 via the X-Space-Id HTTP header, but has no team membership in that space. Request rejected (P0-Phase10.3).","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
