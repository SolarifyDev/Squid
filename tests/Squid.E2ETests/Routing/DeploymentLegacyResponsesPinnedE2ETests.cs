using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of DeploymentController over HTTP through the real API host on a fresh, isolated Postgres database —
/// a preview, a deployment that queues a task, a rollback with nothing to roll back to, missing ids, a permission denial — compared with what
/// the unmodified controller on main answered to the same script (captured once and pinned here). Only the deprecation headers a migration
/// adds, the per-request <c>X-Correlation-ID</c> value and write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class DeploymentLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<DeploymentLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<DeploymentLegacyResponsesPinnedE2ETests> _fixture;

    public DeploymentLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<DeploymentLegacyResponsesPinnedE2ETests> fixture)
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
        yield return new LegacyPin("POST", "/api/releases/create", $"{{\"version\":\"1.0.0\",\"projectId\":{world.ProjectId},\"channelId\":{world.ChannelId}}}", Ok + """ {"data":{"id":1,"version":"1.0.0","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":null,"lastModifiedDate":"<timestamp>","selectedPackages":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployments/preview", $"{{\"deploymentRequestPayload\":{{\"releaseId\":1,\"environmentId\":{world.EnvironmentId}}}}}", Ok + """ {"canDeploy":true,"blockingReasons":[],"availableMachineCount":0,"lifecycleId":1,"allowedEnvironmentIds":[1],"candidateTargets":[],"excludedTargets":[],"steps":[],"message":"Deployment preview passed."}""");
        yield return new LegacyPin("POST", "/api/deployments/preview", $"{{\"deploymentRequestPayload\":{{\"releaseId\":987654,\"environmentId\":{world.EnvironmentId}}}}}", Ok + """ {"canDeploy":false,"blockingReasons":["Release 987654 not found."],"availableMachineCount":0,"lifecycleId":null,"allowedEnvironmentIds":[],"candidateTargets":[],"excludedTargets":[],"steps":[],"message":"Release 987654 not found."}""");
        yield return new LegacyPin("POST", "/api/deployments/create", $"{{\"releaseId\":1,\"environmentId\":{world.EnvironmentId},\"comments\":\"first\"}}", Ok + """ {"data":{"deployment":{"id":1,"name":"Deploy 1.0.0","taskId":1,"spaceId":1,"channelId":1,"projectId":1,"releaseId":1,"machineId":0,"environmentId":1,"json":"{\"ReleaseId\":1,\"EnvironmentId\":1,\"Name\":null,\"Comments\":\"first\",\"ForcePackageDownload\":false,\"ForcePackageRedeployment\":false,\"UseGuidedFailure\":false,\"QueueTime\":null,\"QueueTimeExpiry\":null,\"FormValues\":{},\"SpecificMachineIds\":[],\"ExcludedMachineIds\":[],\"SkipActionIds\":[]}","deployedBy":3,"deployedToMachineIds":"","processSnapshotId":1,"variableSnapshotId":1,"created":"<timestamp>"},"taskId":1},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployments/create", $"{{\"releaseId\":987654,\"environmentId\":{world.EnvironmentId}}}", Ok + """ {"msg":"Deployment validation failed for release 987654 and environment 1: Release 987654 not found.","code":400,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployments/1", null, Ok + """ {"data":{"deployment":{"id":1,"name":"Deploy 1.0.0","taskId":1,"spaceId":1,"channelId":1,"projectId":1,"releaseId":1,"machineId":0,"environmentId":1,"json":"{\"ReleaseId\":1,\"EnvironmentId\":1,\"Name\":null,\"Comments\":\"first\",\"ForcePackageDownload\":false,\"ForcePackageRedeployment\":false,\"UseGuidedFailure\":false,\"QueueTime\":null,\"QueueTimeExpiry\":null,\"FormValues\":{},\"SpecificMachineIds\":[],\"ExcludedMachineIds\":[],\"SkipActionIds\":[]}","deployedBy":3,"deployedToMachineIds":"","processSnapshotId":1,"variableSnapshotId":1,"created":"<timestamp>"},"taskDetails":{"task":{"id":1,"name":"Deploy","description":"Deploy pinned-project release 1.0.0 to pinned-environment","state":"Pending","queueTime":"<timestamp>","startTime":null,"completedTime":null,"lastModifiedDate":"<timestamp>","errorMessage":null,"hasWarningsOrErrors":false,"hasPendingInterruptions":false,"spaceId":1,"projectId":1,"environmentId":1,"durationSeconds":0,"isCompleted":false,"isImported":false},"activityLogs":[],"physicalLogSize":0,"progress":{"progressPercentage":0,"estimatedTimeRemaining":null}}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployments/1?verbose=true&tail=5", null, Ok + """ {"data":{"deployment":{"id":1,"name":"Deploy 1.0.0","taskId":1,"spaceId":1,"channelId":1,"projectId":1,"releaseId":1,"machineId":0,"environmentId":1,"json":"{\"ReleaseId\":1,\"EnvironmentId\":1,\"Name\":null,\"Comments\":\"first\",\"ForcePackageDownload\":false,\"ForcePackageRedeployment\":false,\"UseGuidedFailure\":false,\"QueueTime\":null,\"QueueTimeExpiry\":null,\"FormValues\":{},\"SpecificMachineIds\":[],\"ExcludedMachineIds\":[],\"SkipActionIds\":[]}","deployedBy":3,"deployedToMachineIds":"","processSnapshotId":1,"variableSnapshotId":1,"created":"<timestamp>"},"taskDetails":{"task":{"id":1,"name":"Deploy","description":"Deploy pinned-project release 1.0.0 to pinned-environment","state":"Pending","queueTime":"<timestamp>","startTime":null,"completedTime":null,"lastModifiedDate":"<timestamp>","errorMessage":null,"hasWarningsOrErrors":false,"hasPendingInterruptions":false,"spaceId":1,"projectId":1,"environmentId":1,"durationSeconds":0,"isCompleted":false,"isImported":false},"activityLogs":[],"physicalLogSize":0,"progress":{"progressPercentage":0,"estimatedTimeRemaining":null}}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployments/987654", null, Ok + """ {"msg":"Deployment 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployments/rollback", $"{{\"projectId\":{world.ProjectId},\"environmentId\":{world.EnvironmentId}}}", Ok + """ {"msg":"Cannot roll back project 1 in environment 1: no successful deployment exists for this environment.","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript(DeliveryWorld world)
    {
        yield return new LegacyPin("POST", "/api/deployments/create", $"{{\"releaseId\":1,\"environmentId\":{world.EnvironmentId}}}", Ok + """ {"msg":"Permission denied: DeploymentCreate. Permission DeploymentCreate not granted to user Missing permission 'DeploymentCreate'. Built-in roles that grant it: Space Owner, Project Deployer, Agent Publisher. Assign one of these roles to the API key user, or add 'DeploymentCreate' to their existing role.","code":403,"missingPermission":"DeploymentCreate","suggestedRoles":["Space Owner","Project Deployer","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployments/rollback", $"{{\"projectId\":{world.ProjectId},\"environmentId\":{world.EnvironmentId}}}", Ok + """ {"msg":"Permission denied: DeploymentCreate. Permission DeploymentCreate not granted to user Missing permission 'DeploymentCreate'. Built-in roles that grant it: Space Owner, Project Deployer, Agent Publisher. Assign one of these roles to the API key user, or add 'DeploymentCreate' to their existing role.","code":403,"missingPermission":"DeploymentCreate","suggestedRoles":["Space Owner","Project Deployer","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
    }
}
