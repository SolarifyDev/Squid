using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of ReleaseController over HTTP through the real API host on a fresh, isolated Postgres database —
/// successes, missing ids, a duplicate, a permission denial — compared with what the unmodified controller on main answered to the same
/// script (captured once and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and
/// write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class ReleaseLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<ReleaseLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<ReleaseLegacyResponsesPinnedE2ETests> _fixture;

    public ReleaseLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<ReleaseLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        var world = await DeliverySeed.CreateAsync(_fixture, "pinned");

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript(world));
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript(world));
    }

    private static IEnumerable<LegacyPin> OwnerScript(DeliveryWorld world)
    {
        var create = $"{{\"version\":\"1.0.0\",\"projectId\":{world.ProjectId},\"channelId\":{world.ChannelId},\"releaseNote\":\"first\"}}";

        yield return new LegacyPin("GET", $"/api/releases/list?projectId={world.ProjectId}&pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"releases":[],"currentDeployedReleaseIds":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/create", create, Ok + """ {"data":{"id":1,"version":"1.0.0","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":"first","lastModifiedDate":"<timestamp>","selectedPackages":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/create", create, Ok + """ {"msg":"Release version '1.0.0' already exists for project 1 in channel 1","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/create", $"{{\"version\":\"1.0.1\",\"projectId\":{world.ProjectId},\"channelId\":{world.ChannelId}}}", Ok + """ {"data":{"id":2,"version":"1.0.1","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":null,"lastModifiedDate":"<timestamp>","selectedPackages":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/releases/list?projectId={world.ProjectId}&pageIndex=1&pageSize=1", null, Ok + """ {"data":{"count":2,"releases":[{"id":2,"version":"1.0.1","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":null,"lastModifiedDate":"<timestamp>","selectedPackages":null}],"currentDeployedReleaseIds":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/releases/list?projectId={world.ProjectId}&channelId={world.ChannelId}", null, Ok + """ {"data":{"count":2,"releases":[{"id":2,"version":"1.0.1","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":null,"lastModifiedDate":"<timestamp>","selectedPackages":null},{"id":1,"version":"1.0.0","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":"first","lastModifiedDate":"<timestamp>","selectedPackages":null}],"currentDeployedReleaseIds":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/releases/1", null, Ok + """ {"data":{"id":1,"version":"1.0.0","projectId":1,"channelId":1,"spaceId":1,"createdDate":"<timestamp>","lastModifiedDate":"<timestamp>","selectedPackages":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/releases/987654", null, Ok + """ {"msg":"Release 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/releases/1/variable-snapshot", null, Ok + """ {"data":{"variableSnapshot":{"id":1,"data":{"variables":[]},"createdDate":"<timestamp>","createdBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/releases/987654/variable-snapshot", null, Ok + """ {"msg":"Release 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/releases/1/progression", null, Ok + """ {"data":{"releaseId":1,"releaseVersion":"1.0.0","lifecycleId":1,"lifecycleName":"pinned-lifecycle","phases":[{"phaseId":1,"phaseName":"pinned-lifecycle-phase","sortOrder":1,"isComplete":false,"isOptional":false,"progress":"Current","environments":[{"environmentId":1,"environmentName":"pinned-environment","isAutomatic":false,"canDeploy":true,"deployment":null}]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/releases/987654/progression", null, Ok + """ {"msg":"Release 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/update", "{\"id\":1,\"release\":{\"version\":\"1.0.0-renamed\",\"releaseNote\":\"second\"}}", Ok + """ {"data":{"id":1,"version":"1.0.0-renamed","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":"second","lastModifiedDate":"<timestamp>","selectedPackages":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/update", "{\"id\":987654,\"release\":{\"version\":\"x\"}}", Ok + """ {"msg":"Release 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/update-variables", "{\"releaseId\":1}", "200 [X-Correlation-ID] ");
        yield return new LegacyPin("POST", "/api/releases/update-variables", "{\"releaseId\":987654}", Ok + """ {"msg":"Release 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/delete", "{\"releaseId\":2}", Ok + """ {"msg":"Unable to cast object of type 'System.Threading.Tasks.VoidTaskResult' to type 'Squid.Message.Commands.Deployments.Release.DeleteReleaseResponse'.","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/delete", "{\"releaseId\":987654}", Ok + """ {"msg":"Release 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/releases/list?projectId={world.ProjectId}", null, Ok + """ {"data":{"count":1,"releases":[{"id":1,"version":"1.0.0-renamed","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":"second","lastModifiedDate":"<timestamp>","selectedPackages":null}],"currentDeployedReleaseIds":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript(DeliveryWorld world)
    {
        yield return new LegacyPin("POST", "/api/releases/create", $"{{\"version\":\"9.9.9\",\"projectId\":{world.ProjectId},\"channelId\":{world.ChannelId}}}", Ok + """ {"msg":"Permission denied: ReleaseCreate. Permission ReleaseCreate not granted to user Missing permission 'ReleaseCreate'. Built-in roles that grant it: Space Owner, Project Contributor, Agent Publisher. Assign one of these roles to the API key user, or add 'ReleaseCreate' to their existing role.","code":403,"missingPermission":"ReleaseCreate","suggestedRoles":["Space Owner","Project Contributor","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/releases/delete", "{\"releaseId\":1}", Ok + """ {"msg":"Permission denied: ReleaseDelete. Permission ReleaseDelete not granted to user Missing permission 'ReleaseDelete'. Built-in roles that grant it: Space Owner. Assign one of these roles to the API key user, or add 'ReleaseDelete' to their existing role.","code":403,"missingPermission":"ReleaseDelete","suggestedRoles":["Space Owner"],"errorKind":null,"fieldErrors":null}""");
    }
}
