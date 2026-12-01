using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of ServerTaskController over HTTP through the real API host on a fresh, isolated Postgres database,
/// against the task a real deployment queued — reads, logs, a refused resume, cancel and force-cancel, missing ids, a permission denial, and a space role (task messages are not bound to
/// a space, so only system-level roles reach them) — compared with what the unmodified controller on main answered to the same script (captured once and pinned here). Only the deprecation
/// headers a migration adds, the per-request <c>X-Correlation-ID</c> value and write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class ServerTaskLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<ServerTaskLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<ServerTaskLegacyResponsesPinnedE2ETests> _fixture;

    public ServerTaskLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<ServerTaskLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var administrator = (await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null)).Jwt;
        var viewer = (await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, null)).Jwt;
        var spaceOwner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var world = await DeliverySeed.CreateAsync(_fixture, "pinned");

        await LegacyResponsePins.AssertAsync(_fixture.Client, administrator, 1, AdministratorScript(world));
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, spaceOwner, 1, SpaceOwnerScript());
    }

    private static IEnumerable<LegacyPin> AdministratorScript(DeliveryWorld world)
    {
        yield return new LegacyPin("POST", "/api/releases/create", $"{{\"version\":\"1.0.0\",\"projectId\":{world.ProjectId},\"channelId\":{world.ChannelId}}}", Ok + """ {"data":{"id":1,"version":"1.0.0","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":null,"lastModifiedDate":"<timestamp>","selectedPackages":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployments/create", $"{{\"releaseId\":1,\"environmentId\":{world.EnvironmentId}}}", Ok + """ {"data":{"deployment":{"id":1,"name":"Deploy 1.0.0","taskId":1,"spaceId":1,"channelId":1,"projectId":1,"releaseId":1,"machineId":0,"environmentId":1,"json":"{\"ReleaseId\":1,\"EnvironmentId\":1,\"Name\":null,\"Comments\":null,\"ForcePackageDownload\":false,\"ForcePackageRedeployment\":false,\"UseGuidedFailure\":false,\"QueueTime\":null,\"QueueTimeExpiry\":null,\"FormValues\":{},\"SpecificMachineIds\":[],\"ExcludedMachineIds\":[],\"SkipActionIds\":[]}","deployedBy":3,"deployedToMachineIds":"","processSnapshotId":1,"variableSnapshotId":1,"created":"<timestamp>"},"taskId":1},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/tasks?projectId={world.ProjectId}", null, Ok + """ {"data":{"totalCount":1,"items":[{"id":1,"name":"Deploy","description":"Deploy pinned-project release 1.0.0 to pinned-environment","state":"Pending","queueTime":"<timestamp>","startTime":null,"completedTime":null,"lastModifiedDate":"<timestamp>","errorMessage":null,"hasWarningsOrErrors":false,"hasPendingInterruptions":false,"spaceId":1,"projectId":1,"environmentId":1,"durationSeconds":0,"isCompleted":false,"isImported":false}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/tasks?projectId={world.ProjectId}&state=Success&pageIndex=1&pageSize=5", null, Ok + """ {"data":{"totalCount":0,"items":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1", null, Ok + """ {"data":{"id":1,"name":"Deploy","description":"Deploy pinned-project release 1.0.0 to pinned-environment","state":"Pending","queueTime":"<timestamp>","startTime":null,"completedTime":null,"lastModifiedDate":"<timestamp>","errorMessage":null,"hasWarningsOrErrors":false,"hasPendingInterruptions":false,"spaceId":1,"projectId":1,"environmentId":1,"durationSeconds":0,"isCompleted":false,"isImported":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/987654", null, Ok + """ {"data":null,"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1/details", null, Ok + """ {"data":{"task":{"id":1,"name":"Deploy","description":"Deploy pinned-project release 1.0.0 to pinned-environment","state":"Pending","queueTime":"<timestamp>","startTime":null,"completedTime":null,"lastModifiedDate":"<timestamp>","errorMessage":null,"hasWarningsOrErrors":false,"hasPendingInterruptions":false,"spaceId":1,"projectId":1,"environmentId":1,"durationSeconds":0,"isCompleted":false,"isImported":false},"activityLogs":[],"physicalLogSize":0,"progress":{"progressPercentage":0,"estimatedTimeRemaining":null}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1/details?verbose=true&tail=3", null, Ok + """ {"data":{"task":{"id":1,"name":"Deploy","description":"Deploy pinned-project release 1.0.0 to pinned-environment","state":"Pending","queueTime":"<timestamp>","startTime":null,"completedTime":null,"lastModifiedDate":"<timestamp>","errorMessage":null,"hasWarningsOrErrors":false,"hasPendingInterruptions":false,"spaceId":1,"projectId":1,"environmentId":1,"durationSeconds":0,"isCompleted":false,"isImported":false},"activityLogs":[],"physicalLogSize":0,"progress":{"progressPercentage":0,"estimatedTimeRemaining":null}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/987654/details", null, Ok + """ {"data":null,"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1/logs", null, Ok + """ {"data":{"items":[],"nextAfterSequenceNumber":null,"lastSequenceNumber":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1/logs?afterSequenceNumber=0&take=10", null, Ok + """ {"data":{"items":[],"nextAfterSequenceNumber":null,"lastSequenceNumber":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/987654/logs", null, Ok + """ {"data":{"items":[],"nextAfterSequenceNumber":null,"lastSequenceNumber":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1/nodes/1/logs?take=10", null, Ok + """ {"data":{"items":[],"nextAfterSequenceNumber":null,"lastSequenceNumber":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/1/resume", null, Ok + """ {"msg":"Invalid server task state transition from 'Pending' to 'Executing'","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/987654/resume", null, Ok + """ {"msg":"ServerTask 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/987654/cancel", null, Ok + """ {"msg":"ServerTask 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/1/cancel", null, Ok + """ {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/1/cancel", null, Ok + """ {"msg":"Invalid server task state transition from 'Cancelled' to 'Cancelled'","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/1/force-cancel", null, Ok + """ {"msg":"Invalid server task state transition from 'Cancelled' to 'Cancelled'","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/987654/force-cancel", null, Ok + """ {"msg":"ServerTask 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1", null, Ok + """ {"data":{"id":1,"name":"Deploy","description":"Deploy pinned-project release 1.0.0 to pinned-environment","state":"Cancelled","queueTime":"<timestamp>","startTime":null,"completedTime":"<timestamp>","lastModifiedDate":"<timestamp>","errorMessage":null,"hasWarningsOrErrors":false,"hasPendingInterruptions":false,"spaceId":1,"projectId":1,"environmentId":1,"durationSeconds":0,"isCompleted":true,"isImported":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("GET", "/api/tasks/1", null, Ok + """ {"data":{"id":1,"name":"Deploy","description":"Deploy pinned-project release 1.0.0 to pinned-environment","state":"Cancelled","queueTime":"<timestamp>","startTime":null,"completedTime":"<timestamp>","lastModifiedDate":"<timestamp>","errorMessage":null,"hasWarningsOrErrors":false,"hasPendingInterruptions":false,"spaceId":1,"projectId":1,"environmentId":1,"durationSeconds":0,"isCompleted":true,"isImported":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/1/cancel", null, Ok + """ {"msg":"Permission denied: TaskCancel. Permission TaskCancel not granted to user Missing permission 'TaskCancel'. Built-in roles that grant it: System Administrator, Space Owner, Project Deployer, Environment Manager. Assign one of these roles to the API key user, or add 'TaskCancel' to their existing role.","code":403,"missingPermission":"TaskCancel","suggestedRoles":["System Administrator","Space Owner","Project Deployer","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/tasks/1/resume", null, Ok + """ {"msg":"Permission denied: TaskCreate. Permission TaskCreate not granted to user Missing permission 'TaskCreate'. Built-in roles that grant it: System Administrator, Space Owner, Project Deployer, Environment Manager. Assign one of these roles to the API key user, or add 'TaskCreate' to their existing role.","code":403,"missingPermission":"TaskCreate","suggestedRoles":["System Administrator","Space Owner","Project Deployer","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> SpaceOwnerScript()
    {
        yield return new LegacyPin("GET", "/api/tasks/1", null, Ok + """ {"msg":"Permission denied: TaskView. No roles match the requested space context Missing permission 'TaskView'. Built-in roles that grant it: System Administrator, Space Owner, Project Deployer, Project Contributor, Project Viewer, Environment Manager, Agent Publisher. Assign one of these roles to the API key user, or add 'TaskView' to their existing role.","code":403,"missingPermission":"TaskView","suggestedRoles":["System Administrator","Space Owner","Project Deployer","Project Contributor","Project Viewer","Environment Manager","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1/logs", null, Ok + """ {"msg":"Permission denied: TaskView. No roles match the requested space context Missing permission 'TaskView'. Built-in roles that grant it: System Administrator, Space Owner, Project Deployer, Project Contributor, Project Viewer, Environment Manager, Agent Publisher. Assign one of these roles to the API key user, or add 'TaskView' to their existing role.","code":403,"missingPermission":"TaskView","suggestedRoles":["System Administrator","Space Owner","Project Deployer","Project Contributor","Project Viewer","Environment Manager","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
    }
}
