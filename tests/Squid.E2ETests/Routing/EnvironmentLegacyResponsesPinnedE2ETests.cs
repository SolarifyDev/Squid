using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of EnvironmentController over HTTP through the real API host on a fresh, isolated Postgres database —
/// successes, missing ids, a permission denial — compared with what the unmodified controller on main answered to the same script
/// (captured once and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and
/// write-time timestamps may differ. Every environment body has since gained one field, <c>isProtected</c> (false for every environment
/// these routes write), because the environment DTO is shared with the canonical routes.
/// </summary>
[Trait("Category", "E2E")]
public class EnvironmentLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<EnvironmentLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<EnvironmentLegacyResponsesPinnedE2ETests> _fixture;

    public EnvironmentLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<EnvironmentLegacyResponsesPinnedE2ETests> fixture)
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
        yield return new LegacyPin("GET", "/api/environments/list", null, Ok + """ {"data":{"count":0,"environments":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/environments/create", "{\"spaceId\":1,\"name\":\"pinned-staging\",\"slug\":\"pinned-staging\",\"description\":\"first\",\"sortOrder\":2}", Ok + """ {"data":{"environment":{"id":1,"spaceId":1,"slug":"pinned-staging","name":"pinned-staging","description":"first","sortOrder":2,"useGuidedFailure":false,"allowDynamicInfrastructure":false,"isProtected":false,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/environments/create", "{\"spaceId\":1,\"name\":\"pinned-production\",\"slug\":\"pinned-production\",\"sortOrder\":1,\"useGuidedFailure\":true}", Ok + """ {"data":{"environment":{"id":2,"spaceId":1,"slug":"pinned-production","name":"pinned-production","description":null,"sortOrder":1,"useGuidedFailure":true,"allowDynamicInfrastructure":false,"isProtected":false,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/environments/update", "{\"id\":1,\"spaceId\":1,\"name\":\"pinned-renamed\",\"slug\":\"pinned-renamed\",\"sortOrder\":3}", Ok + """ {"data":{"environment":{"id":1,"spaceId":1,"slug":"pinned-renamed","name":"pinned-renamed","description":null,"sortOrder":3,"useGuidedFailure":false,"allowDynamicInfrastructure":false,"isProtected":false,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/environments/update", "{\"id\":987654,\"spaceId\":1,\"name\":\"missing\"}", Ok + """ {"msg":"Environment not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/environments/list?pageIndex=1&pageSize=1", null, Ok + """ {"data":{"count":2,"environments":[{"id":2,"spaceId":1,"slug":"pinned-production","name":"pinned-production","description":null,"sortOrder":1,"useGuidedFailure":true,"allowDynamicInfrastructure":false,"isProtected":false,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/environments/delete", "{\"ids\":[1,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/environments/list", null, Ok + """ {"data":{"count":1,"environments":[{"id":2,"spaceId":1,"slug":"pinned-production","name":"pinned-production","description":null,"sortOrder":1,"useGuidedFailure":true,"allowDynamicInfrastructure":false,"isProtected":false,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("POST", "/api/environments/create", "{\"spaceId\":1,\"name\":\"denied\"}", Ok + """ {"msg":"Permission denied: EnvironmentCreate. Permission EnvironmentCreate not granted to user Missing permission 'EnvironmentCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'EnvironmentCreate' to their existing role.","code":403,"missingPermission":"EnvironmentCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/environments/delete", "{\"ids\":[987654]}", Ok + """ {"msg":"Permission denied: EnvironmentDelete. Permission EnvironmentDelete not granted to user Missing permission 'EnvironmentDelete'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'EnvironmentDelete' to their existing role.","code":403,"missingPermission":"EnvironmentDelete","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
    }
}
