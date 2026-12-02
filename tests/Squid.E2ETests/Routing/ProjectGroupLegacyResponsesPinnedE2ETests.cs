using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of ProjectGroupController over HTTP through the real API host on a fresh, isolated Postgres database —
/// successes, missing ids, another space's group, a permission denial — compared with what the unmodified controller on main answered to
/// the same script (captured once and pinned here). Only the deprecation headers a migration adds and the per-request
/// <c>X-Correlation-ID</c> value may differ.
/// </summary>
[Trait("Category", "E2E")]
public class ProjectGroupLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<ProjectGroupLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<ProjectGroupLegacyResponsesPinnedE2ETests> _fixture;

    public ProjectGroupLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<ProjectGroupLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript());
    }

    private static IEnumerable<LegacyPin> OwnerScript()
    {
        yield return new LegacyPin("GET", "/api/project-groups/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"projectGroups":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/project-groups/create", "{\"projectGroup\":{\"name\":\"pinned-group\",\"description\":\"first\",\"spaceId\":1}}", Ok + """ {"data":{"id":1,"name":"pinned-group","description":"first","spaceId":1,"slug":"pinned-group"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/project-groups/update", "{\"id\":1,\"projectGroup\":{\"name\":\"pinned-renamed\",\"description\":\"second\",\"spaceId\":1}}", Ok + """ {"data":{"id":1,"name":"pinned-renamed","description":"second","spaceId":1,"slug":"pinned-group"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/project-groups/update", "{\"id\":987654,\"projectGroup\":{\"name\":\"missing\",\"spaceId\":1}}", Ok + """ {"msg":"ProjectGroup 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/project-groups/update", "{\"id\":1,\"projectGroup\":{\"name\":\"other-space\",\"spaceId\":2}}", Ok + """ {"msg":"Permission denied: ProjectEdit. No roles match the requested space context Missing permission 'ProjectEdit'. Built-in roles that grant it: Space Owner, Project Contributor. Assign one of these roles to the API key user, or add 'ProjectEdit' to their existing role.","code":403,"missingPermission":"ProjectEdit","suggestedRoles":["Space Owner","Project Contributor"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/project-groups/update", "{\"id\":1}", Ok + """ {"msg":"Permission denied: ProjectEdit. SpaceOnly permission requires SpaceId context. Command must implement ISpaceScoped. Missing permission 'ProjectEdit'. Built-in roles that grant it: Space Owner, Project Contributor. Assign one of these roles to the API key user, or add 'ProjectEdit' to their existing role.","code":403,"missingPermission":"ProjectEdit","suggestedRoles":["Space Owner","Project Contributor"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/project-groups/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":1,"projectGroups":[{"id":1,"name":"pinned-renamed","description":"second","spaceId":1,"slug":"pinned-group"}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/project-groups/delete", "{\"ids\":[1,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/project-groups/list", null, Ok + """ {"data":{"count":0,"projectGroups":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("POST", "/api/project-groups/create", "{\"projectGroup\":{\"name\":\"denied\",\"spaceId\":1}}", Ok + """ {"msg":"Permission denied: ProjectCreate. Permission ProjectCreate not granted to user Missing permission 'ProjectCreate'. Built-in roles that grant it: Space Owner, Agent Publisher. Assign one of these roles to the API key user, or add 'ProjectCreate' to their existing role.","code":403,"missingPermission":"ProjectCreate","suggestedRoles":["Space Owner","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/project-groups/delete", "{\"ids\":[987654]}", Ok + """ {"msg":"Permission denied: ProjectDelete. Permission ProjectDelete not granted to user Missing permission 'ProjectDelete'. Built-in roles that grant it: Space Owner. Assign one of these roles to the API key user, or add 'ProjectDelete' to their existing role.","code":403,"missingPermission":"ProjectDelete","suggestedRoles":["Space Owner"],"errorKind":null,"fieldErrors":null}""");
    }
}
