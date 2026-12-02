using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of LifeCycleController over HTTP through the real API host on a fresh, isolated Postgres database —
/// successes, missing ids, a permission denial — compared with what the unmodified controller on main answered to the same script
/// (captured once and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and
/// write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class LifeCycleLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<LifeCycleLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<LifeCycleLegacyResponsesPinnedE2ETests> _fixture;

    public LifeCycleLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<LifeCycleLegacyResponsesPinnedE2ETests> fixture)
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
        var lifecycle = "{\"lifecycle\":{\"name\":\"pinned-lifecycle\",\"spaceId\":1,\"slug\":\"pinned-lifecycle\",\"releaseRetentionUnit\":0,\"releaseRetentionQuantity\":3,\"releaseRetentionKeepForever\":false,\"tentacleRetentionUnit\":0,\"tentacleRetentionQuantity\":0,\"tentacleRetentionKeepForever\":true},\"phases\":[{\"name\":\"first\",\"sortOrder\":1,\"automaticDeploymentTargetIds\":[],\"optionalDeploymentTargetIds\":[]}]}";
        var renamed = lifecycle.Replace("pinned-lifecycle", "pinned-renamed").Replace("\"first\"", "\"only\"");

        yield return new LegacyPin("GET", "/api/lifecycles/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"lifeCycles":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/lifecycles/create", $"{{\"lifecyclePhase\":{lifecycle}}}", Ok + """ {"data":{"lifecyclePhase":{"lifecycle":{"id":1,"name":"pinned-lifecycle","spaceId":1,"slug":"pinned-lifecycle","releaseRetentionUnit":0,"releaseRetentionQuantity":3,"releaseRetentionKeepForever":false,"tentacleRetentionUnit":0,"tentacleRetentionQuantity":0,"tentacleRetentionKeepForever":true},"phases":[{"id":1,"lifecycleId":1,"name":"first","sortOrder":1,"automaticDeploymentTargetIds":[],"optionalDeploymentTargetIds":[],"minimumEnvironmentsBeforePromotion":0,"isOptionalPhase":false,"isPriorityPhase":false,"releaseRetentionUnit":null,"releaseRetentionQuantity":null,"releaseRetentionKeepForever":null,"tentacleRetentionUnit":null,"tentacleRetentionQuantity":null,"tentacleRetentionKeepForever":null}]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/lifecycles/list", null, Ok + """ {"data":{"count":1,"lifeCycles":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/lifecycles/update", $"{{\"id\":1,\"lifecyclePhase\":{renamed}}}", Ok + """ {"data":{"lifecyclePhase":{"lifecycle":{"id":1,"name":"pinned-renamed","spaceId":1,"slug":"pinned-renamed","releaseRetentionUnit":0,"releaseRetentionQuantity":3,"releaseRetentionKeepForever":false,"tentacleRetentionUnit":0,"tentacleRetentionQuantity":0,"tentacleRetentionKeepForever":true},"phases":[{"id":2,"lifecycleId":1,"name":"only","sortOrder":1,"automaticDeploymentTargetIds":[],"optionalDeploymentTargetIds":[],"minimumEnvironmentsBeforePromotion":0,"isOptionalPhase":false,"isPriorityPhase":false,"releaseRetentionUnit":null,"releaseRetentionQuantity":null,"releaseRetentionKeepForever":null,"tentacleRetentionUnit":null,"tentacleRetentionQuantity":null,"tentacleRetentionKeepForever":null}]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/lifecycles/update", $"{{\"id\":987654,\"lifecyclePhase\":{renamed.Replace("pinned-renamed", "pinned-missing")}}}", Ok + """ {"msg":"Value cannot be null. (Parameter 'entity')","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/lifecycles/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":1,"lifeCycles":[{"lifecycle":{"id":1,"name":"pinned-renamed","spaceId":1,"slug":"pinned-renamed","releaseRetentionUnit":0,"releaseRetentionQuantity":3,"releaseRetentionKeepForever":false,"tentacleRetentionUnit":0,"tentacleRetentionQuantity":0,"tentacleRetentionKeepForever":true},"phases":[{"id":2,"lifecycleId":1,"name":"only","sortOrder":1,"automaticDeploymentTargetIds":[],"optionalDeploymentTargetIds":[],"minimumEnvironmentsBeforePromotion":0,"isOptionalPhase":false,"isPriorityPhase":false,"releaseRetentionUnit":null,"releaseRetentionQuantity":null,"releaseRetentionKeepForever":null,"tentacleRetentionUnit":null,"tentacleRetentionQuantity":null,"tentacleRetentionKeepForever":null}]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/lifecycles/delete", "{\"ids\":[1,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/lifecycles/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"lifeCycles":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("GET", "/api/lifecycles/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"lifeCycles":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/lifecycles/create", "{\"lifecyclePhase\":{\"lifecycle\":{\"name\":\"denied\",\"spaceId\":1,\"slug\":\"denied\"},\"phases\":[]}}", Ok + """ {"msg":"Permission denied: LifecycleCreate. Permission LifecycleCreate not granted to user Missing permission 'LifecycleCreate'. Built-in roles that grant it: Space Owner. Assign one of these roles to the API key user, or add 'LifecycleCreate' to their existing role.","code":403,"missingPermission":"LifecycleCreate","suggestedRoles":["Space Owner"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/lifecycles/delete", "{\"ids\":[987654]}", Ok + """ {"msg":"Permission denied: LifecycleDelete. Permission LifecycleDelete not granted to user Missing permission 'LifecycleDelete'. Built-in roles that grant it: Space Owner. Assign one of these roles to the API key user, or add 'LifecycleDelete' to their existing role.","code":403,"missingPermission":"LifecycleDelete","suggestedRoles":["Space Owner"],"errorKind":null,"fieldErrors":null}""");
    }
}
