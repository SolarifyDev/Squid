using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of SpaceController over HTTP through the real API host on a fresh, isolated Postgres database — successes,
/// missing ids, the default space, managers, permission denials — compared with what the unmodified controller on main answered to the same
/// script (captured once and pinned here). Only the deprecation headers a migration adds and the per-request X-Correlation-ID value may differ.
/// </summary>
[Trait("Category", "E2E")]
public class SpaceLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<SpaceLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<SpaceLegacyResponsesPinnedE2ETests> _fixture;

    public SpaceLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<SpaceLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, "pinned-admin");
        var person = await IdentityTestUsers.CreatePersonAsync(_fixture, "pinned-person");
        var adminId = await IdentityTestUsers.UserIdAsync(_fixture, "pinned-admin");

        await LegacyResponsePins.AssertAsync(_fixture.Client, admin.Jwt, 1, AdministratorScript(adminId));
        await LegacyResponsePins.AssertAsync(_fixture.Client, person.Jwt, 1, PersonScript());
    }

    private static IEnumerable<LegacyPin> AdministratorScript(int adminId)
    {
        yield return new LegacyPin("GET", "/api/spaces/list", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[{"id":1,"name":"Default","slug":"default","description":"","isDefault":true,"taskQueueStopped":false,"isPrivate":false}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/spaces/1", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":1,"name":"Default","slug":"default","description":"","isDefault":true,"taskQueueStopped":false,"isPrivate":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/spaces/987654", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Space 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/spaces/create", "{\"name\":\"pinned-space\",\"slug\":\"pinned-space\",\"description\":\"first\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":2,"name":"pinned-space","slug":"pinned-space","description":"first","isDefault":false,"taskQueueStopped":false,"isPrivate":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/spaces/update", $"{{\"id\":2,\"name\":\"pinned-renamed\",\"slug\":\"pinned-space\",\"description\":\"second\",\"ownerUserIds\":[{adminId}]}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":2,"name":"pinned-renamed","slug":"pinned-space","description":"second","isDefault":false,"taskQueueStopped":false,"isPrivate":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/spaces/update", "{\"id\":987654,\"name\":\"missing\",\"slug\":\"missing\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Space 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/spaces/2/managers", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"teams":[],"users":[{"userId":3,"userName":"pinned-admin","displayName":"pinned-admin"}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/spaces/987654/managers", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Space 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/spaces/delete", "{\"id\":1}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Cannot delete the default space","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/spaces/delete", "{\"id\":987654}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Space 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/spaces/delete", "{\"id\":2}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/spaces/list", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[{"id":1,"name":"Default","slug":"default","description":"","isDefault":true,"taskQueueStopped":false,"isPrivate":false}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> PersonScript()
    {
        yield return new LegacyPin("GET", "/api/spaces/list", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Permission denied: SpaceView. No roles assigned to user's teams Missing permission 'SpaceView'. Built-in roles that grant it: System Administrator. Assign one of these roles to the API key user, or add 'SpaceView' to their existing role.","code":403,"missingPermission":"SpaceView","suggestedRoles":["System Administrator"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/spaces/create", "{\"name\":\"denied\",\"slug\":\"denied\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Permission denied: SpaceCreate. No roles assigned to user's teams Missing permission 'SpaceCreate'. Built-in roles that grant it: System Administrator. Assign one of these roles to the API key user, or add 'SpaceCreate' to their existing role.","code":403,"missingPermission":"SpaceCreate","suggestedRoles":["System Administrator"],"errorKind":null,"fieldErrors":null}""");
    }
}
