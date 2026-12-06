using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of VariableSetController over HTTP through the real API host on a fresh, isolated Postgres database —
/// a project's set and a library set, a sensitive value masked on read and kept when the mask is posted back, a stale version (409 in the
/// envelope), missing ids, a permission denial — compared with what the unmodified controller on main answered to the same script
/// (captured once and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and
/// write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class VariableSetLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<VariableSetLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<VariableSetLegacyResponsesPinnedE2ETests> _fixture;

    public VariableSetLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<VariableSetLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        var project = await PinnedProject.CreateAsync(_fixture, owner, "pinned-project");

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript(project));
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript(project));
    }

    private static IEnumerable<LegacyPin> OwnerScript(PinnedProject project)
    {
        const string variables = "[{\"name\":\"Plain\",\"value\":\"visible\",\"type\":1,\"sortOrder\":1,\"scopes\":[]},{\"name\":\"Secret\",\"value\":\"s3cret\",\"type\":2,\"isSensitive\":true,\"sortOrder\":2,\"scopes\":[]}]";
        const string masked = "[{\"name\":\"Plain\",\"value\":\"changed\",\"type\":1,\"sortOrder\":1,\"scopes\":[]},{\"name\":\"Secret\",\"value\":\"***SENSITIVE***\",\"type\":2,\"isSensitive\":true,\"sortOrder\":2,\"scopes\":[]}]";
        var library = $"\"name\":\"pinned-library\",\"description\":\"pinned\",\"ownerId\":0,\"ownerType\":2,\"spaceId\":1";

        yield return new LegacyPin("GET", "/api/variable-sets/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":1,"variableSets":[{"id":1,"name":"","description":null,"ownerType":1,"ownerId":1,"version":1,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/variable-sets/list?ownerType=1&ownerId={project.ProjectId}", null, Ok + """ {"data":{"count":1,"variableSets":[{"id":1,"name":"","description":null,"ownerType":1,"ownerId":1,"version":1,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/create", $"{{{library},\"variables\":{variables}}}", Ok + """ {"data":{"variableSet":{"id":2,"name":"pinned-library","description":"pinned","ownerType":2,"ownerId":1,"version":1,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/variable-sets/detail/2", null, Ok + """ {"data":{"variableSet":{"id":2,"name":"pinned-library","description":"pinned","ownerType":2,"ownerId":1,"version":1,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[{"id":1,"variableSetId":2,"name":"Plain","value":"visible","description":null,"type":1,"isSensitive":false,"sortOrder":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3,"promptLabel":null,"promptDescription":null,"promptRequired":false,"isPrompted":false,"scopes":[]},{"id":2,"variableSetId":2,"name":"Secret","value":"***SENSITIVE***","description":null,"type":2,"isSensitive":true,"sortOrder":2,"lastModifiedDate":"<timestamp>","lastModifiedBy":3,"promptLabel":null,"promptDescription":null,"promptRequired":false,"isPrompted":false,"scopes":[]}]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/variable-sets/detail/987654", null, Ok + """ {"data":{"variableSet":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/update", $"{{\"id\":2,{library.Replace("pinned-library", "pinned-renamed")},\"version\":1,\"variables\":{masked}}}", Ok + """ {"data":{"variableSet":{"id":2,"name":"pinned-renamed","description":"pinned","ownerType":2,"ownerId":0,"version":2,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/update", $"{{\"id\":2,{library},\"version\":1,\"variables\":{masked}}}", Ok + """ {"msg":"Variable set 2 was changed by someone else (version 2, this save was based on version 1). Reload the variables and save again.","code":409,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/update", $"{{\"id\":987654,{library},\"variables\":[]}}", Ok + """ {"msg":"VariableSet 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/variable-sets/detail/2", null, Ok + """ {"data":{"variableSet":{"id":2,"name":"pinned-renamed","description":"pinned","ownerType":2,"ownerId":0,"version":2,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[{"id":3,"variableSetId":2,"name":"Plain","value":"changed","description":null,"type":1,"isSensitive":false,"sortOrder":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3,"promptLabel":null,"promptDescription":null,"promptRequired":false,"isPrompted":false,"scopes":[]},{"id":4,"variableSetId":2,"name":"Secret","value":"***SENSITIVE***","description":null,"type":2,"isSensitive":true,"sortOrder":2,"lastModifiedDate":"<timestamp>","lastModifiedBy":3,"promptLabel":null,"promptDescription":null,"promptRequired":false,"isPrompted":false,"scopes":[]}]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/update", $"{{\"id\":{project.VariableSetId},\"name\":\"pinned-project\",\"ownerId\":{project.ProjectId},\"ownerType\":1,\"spaceId\":1,\"variables\":{variables}}}", Ok + """ {"data":{"variableSet":{"id":1,"name":"pinned-project","description":null,"ownerType":1,"ownerId":1,"version":2,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/variable-sets/list?pageIndex=1&pageSize=10&keyword=renamed", null, Ok + """ {"data":{"count":2,"variableSets":[{"id":1,"name":"pinned-project","description":null,"ownerType":1,"ownerId":1,"version":2,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[]},{"id":2,"name":"pinned-renamed","description":"pinned","ownerType":2,"ownerId":2,"version":2,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/delete", "{\"id\":2}", Ok + """ {"data":{"message":"VariableSet deleted successfully"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/delete", "{\"id\":987654}", Ok + """ {"msg":"VariableSet 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/variable-sets/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":1,"variableSets":[{"id":1,"name":"pinned-project","description":null,"ownerType":1,"ownerId":1,"version":2,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript(PinnedProject project)
    {
        yield return new LegacyPin("GET", $"/api/variable-sets/detail/{project.VariableSetId}", null, Ok + """ {"data":{"variableSet":{"id":1,"name":"pinned-project","description":null,"ownerType":1,"ownerId":1,"version":2,"relatedDocumentIds":null,"lastModifiedDate":"<timestamp>","spaceId":1,"variables":[{"id":5,"variableSetId":1,"name":"Plain","value":"visible","description":null,"type":1,"isSensitive":false,"sortOrder":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3,"promptLabel":null,"promptDescription":null,"promptRequired":false,"isPrompted":false,"scopes":[]},{"id":6,"variableSetId":1,"name":"Secret","value":"***SENSITIVE***","description":null,"type":2,"isSensitive":true,"sortOrder":2,"lastModifiedDate":"<timestamp>","lastModifiedBy":3,"promptLabel":null,"promptDescription":null,"promptRequired":false,"isPrompted":false,"scopes":[]}]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/update", $"{{\"id\":{project.VariableSetId},\"name\":\"denied\",\"ownerId\":{project.ProjectId},\"ownerType\":1,\"spaceId\":1,\"variables\":[]}}", Ok + """ {"msg":"Permission denied: VariableEdit. Permission VariableEdit not granted to user Missing permission 'VariableEdit'. Built-in roles that grant it: Space Owner, Project Contributor. Assign one of these roles to the API key user, or add 'VariableEdit' to their existing role.","code":403,"missingPermission":"VariableEdit","suggestedRoles":["Space Owner","Project Contributor"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/variable-sets/delete", $"{{\"id\":{project.VariableSetId}}}", Ok + """ {"msg":"Permission denied: VariableEdit. Permission VariableEdit not granted to user Missing permission 'VariableEdit'. Built-in roles that grant it: Space Owner, Project Contributor. Assign one of these roles to the API key user, or add 'VariableEdit' to their existing role.","code":403,"missingPermission":"VariableEdit","suggestedRoles":["Space Owner","Project Contributor"],"errorKind":null,"fieldErrors":null}""");
    }
}
