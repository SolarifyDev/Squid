using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of TeamController over HTTP through the real API host on a fresh, isolated Postgres database — the team
/// itself, its members and its role assignments, missing ids and permission denials — compared with what the unmodified controller on main
/// answered to the same script (captured once and pinned here). Only the deprecation headers a migration adds and the per-request
/// X-Correlation-ID value may differ.
/// </summary>
[Trait("Category", "E2E")]
public class TeamLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<TeamLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<TeamLegacyResponsesPinnedE2ETests> _fixture;

    public TeamLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<TeamLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, "pinned-admin");
        var person = await IdentityTestUsers.CreatePersonAsync(_fixture, "pinned-person");
        var personId = await IdentityTestUsers.UserIdAsync(_fixture, "pinned-person");

        await LegacyResponsePins.AssertAsync(_fixture.Client, admin.Jwt, 1, AdministratorScript(personId));
        await LegacyResponsePins.AssertAsync(_fixture.Client, person.Jwt, 1, PersonScript());
    }

    private static IEnumerable<LegacyPin> AdministratorScript(int personId)
    {
        yield return new LegacyPin("POST", "/api/teams/create", "{\"name\":\"pinned-team\",\"description\":\"first\",\"spaceId\":1}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":5,"name":"pinned-team","description":"first","spaceId":1,"isBuiltIn":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/update", "{\"id\":5,\"name\":\"pinned-renamed\",\"description\":\"second\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":5,"name":"pinned-renamed","description":"second","spaceId":1,"isBuiltIn":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/update", "{\"id\":987654,\"name\":\"missing\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Team 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/teams/list?spaceId=1", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[{"id":1,"name":"Squid Administrators","description":"Built-in administrators team","spaceId":0,"isBuiltIn":true},{"id":2,"name":"Everyone","description":"All users","spaceId":0,"isBuiltIn":true},{"id":3,"name":"Internal Service Accounts","description":"Reserved team for the InternalUser system account (Tentacle install bootstrap, automation). Do NOT add human users -- assigning here silently grants them SystemServiceAccount permissions.","spaceId":0,"isBuiltIn":true},{"id":4,"name":"administrators-3","description":null,"spaceId":1,"isBuiltIn":false},{"id":5,"name":"pinned-renamed","description":"second","spaceId":1,"isBuiltIn":false}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/teams/5", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":5,"name":"pinned-renamed","description":"second","spaceId":1,"isBuiltIn":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/teams/987654", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Team 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/5/members/add", $"{{\"userId\":{personId}}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/987654/members/add", $"{{\"userId\":{personId}}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Team 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/teams/5/members", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[{"teamId":5,"userId":4,"userName":"pinned-person","displayName":"pinned-person"}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/5/roles/assign", "{\"userRoleId\":5}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":6,"teamId":5,"userRoleId":5,"userRoleName":"Project Viewer","spaceId":1,"projectIds":[],"environmentIds":[],"projectGroupIds":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/teams/5/roles", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[{"id":6,"teamId":5,"userRoleId":5,"userRoleName":"Project Viewer","spaceId":1,"projectIds":[],"environmentIds":[],"projectGroupIds":[]}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/5/roles/6/scope", "{\"projectIds\":[7],\"environmentIds\":[],\"projectGroupIds\":[]}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":6,"teamId":5,"userRoleId":5,"userRoleName":"Project Viewer","spaceId":1,"projectIds":[7],"environmentIds":[],"projectGroupIds":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/5/roles/987654/scope", "{\"projectIds\":[],\"environmentIds\":[],\"projectGroupIds\":[]}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Scoped user role 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/5/roles/remove", "{\"scopedUserRoleId\":6}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/5/roles/remove", "{\"scopedUserRoleId\":987654}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/5/members/remove", $"{{\"userId\":{personId}}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/teams/5/members", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/delete", "{\"id\":5}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/delete", "{\"id\":987654}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Team 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/update", "{\"id\":2,\"name\":\"everyone-renamed\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Cannot modify a built-in team","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/2/members/add", $"{{\"userId\":{personId}}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Cannot manually add members to the Everyone team","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/2/members/remove", $"{{\"userId\":{personId}}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Cannot manually remove members from the Everyone team","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/delete", "{\"id\":2}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Cannot delete a built-in team","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> PersonScript()
    {
        yield return new LegacyPin("POST", "/api/teams/create", "{\"name\":\"denied\",\"spaceId\":1}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Permission denied: TeamCreate. No roles assigned to user's teams Missing permission 'TeamCreate'. Built-in roles that grant it: System Administrator, Space Owner. Assign one of these roles to the API key user, or add 'TeamCreate' to their existing role.","code":403,"missingPermission":"TeamCreate","suggestedRoles":["System Administrator","Space Owner"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/teams/list?spaceId=1", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Permission denied: TeamView. No roles assigned to user's teams Missing permission 'TeamView'. Built-in roles that grant it: System Administrator, Space Owner. Assign one of these roles to the API key user, or add 'TeamView' to their existing role.","code":403,"missingPermission":"TeamView","suggestedRoles":["System Administrator","Space Owner"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/teams/1/members/add", "{\"userId\":1}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"User 4 attempted to access SpaceId=1 via the X-Space-Id HTTP header, but has no team membership in that space. Request rejected (P0-Phase10.3).","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
