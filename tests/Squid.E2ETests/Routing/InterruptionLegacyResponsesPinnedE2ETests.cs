using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.Deployments;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of InterruptionController over HTTP through the real API host on a fresh, isolated Postgres database,
/// against a manual intervention raised on the task a real deployment queued — listing, taking responsibility, submitting, missing ids, a
/// permission denial — compared with what the unmodified controller on main answered to the same script (captured once and pinned here).
/// Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class InterruptionLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<InterruptionLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<InterruptionLegacyResponsesPinnedE2ETests> _fixture;

    public InterruptionLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<InterruptionLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        var world = await DeliverySeed.CreateAsync(_fixture, "pinned");

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, DeployScript(world));
        await RaiseInterruptionsAsync(taskId: 1, deploymentId: 1, count: 2);
        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript());
    }

    private static IEnumerable<LegacyPin> DeployScript(DeliveryWorld world)
    {
        yield return new LegacyPin("POST", "/api/releases/create", $"{{\"version\":\"1.0.0\",\"projectId\":{world.ProjectId},\"channelId\":{world.ChannelId}}}", Ok + """ {"data":{"id":1,"version":"1.0.0","createdDate":"<timestamp>","projectId":1,"projectVariableSetSnapshotId":1,"projectDeploymentProcessSnapshotId":1,"channelId":1,"spaceId":1,"releaseNote":null,"lastModifiedDate":"<timestamp>","selectedPackages":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployments/create", $"{{\"releaseId\":1,\"environmentId\":{world.EnvironmentId}}}", Ok + """ {"data":{"deployment":{"id":1,"name":"Deploy 1.0.0","taskId":1,"spaceId":1,"channelId":1,"projectId":1,"releaseId":1,"machineId":0,"environmentId":1,"json":"{\"ReleaseId\":1,\"EnvironmentId\":1,\"Name\":null,\"Comments\":null,\"ForcePackageDownload\":false,\"ForcePackageRedeployment\":false,\"UseGuidedFailure\":false,\"QueueTime\":null,\"QueueTimeExpiry\":null,\"FormValues\":{},\"SpecificMachineIds\":[],\"ExcludedMachineIds\":[],\"SkipActionIds\":[]}","deployedBy":3,"deployedToMachineIds":"","processSnapshotId":1,"variableSnapshotId":1,"created":"<timestamp>"},"taskId":1},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> OwnerScript()
    {
        yield return new LegacyPin("GET", "/api/tasks/1/interruptions", null, Ok + """ {"interruptions":[{"id":1,"serverTaskId":1,"interruptionType":2,"stepName":"pinned-step-1","actionName":"pinned-action-1","machineName":"","form":null,"responsibleUserId":null,"responsibleTeamIds":null,"canTakeResponsibility":true,"isAdministratorOverride":false,"isPending":true,"createdDate":"<timestamp>"},{"id":2,"serverTaskId":1,"interruptionType":2,"stepName":"pinned-step-2","actionName":"pinned-action-2","machineName":"","form":null,"responsibleUserId":null,"responsibleTeamIds":null,"canTakeResponsibility":true,"isAdministratorOverride":false,"isPending":true,"createdDate":"<timestamp>"}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/987654/interruptions", null, Ok + """ {"interruptions":[],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("PUT", "/api/interruptions/1/responsible", "{\"userId\":\"pinned-user\"}", Ok + """ {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("PUT", "/api/interruptions/987654/responsible", "{}", Ok + """ {"msg":"DeploymentInterruption 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/interruptions/1/submit", "{\"values\":{\"Result\":\"Proceed\",\"Notes\":\"pinned\"}}", Ok + """ {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/interruptions/987654/submit", "{\"values\":{}}", Ok + """ {"msg":"DeploymentInterruption 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/tasks/1/interruptions", null, Ok + """ {"interruptions":[{"id":2,"serverTaskId":1,"interruptionType":2,"stepName":"pinned-step-2","actionName":"pinned-action-2","machineName":"","form":null,"responsibleUserId":null,"responsibleTeamIds":null,"canTakeResponsibility":true,"isAdministratorOverride":false,"isPending":true,"createdDate":"<timestamp>"}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("PUT", "/api/interruptions/2/responsible", "{}", Ok + """ {"msg":"Permission denied: InterruptionSubmit. Permission InterruptionSubmit not granted to user Missing permission 'InterruptionSubmit'. Built-in roles that grant it: Space Owner, Project Deployer. Assign one of these roles to the API key user, or add 'InterruptionSubmit' to their existing role.","code":403,"missingPermission":"InterruptionSubmit","suggestedRoles":["Space Owner","Project Deployer"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/interruptions/2/submit", "{\"values\":{}}", Ok + """ {"msg":"Permission denied: InterruptionSubmit. Permission InterruptionSubmit not granted to user Missing permission 'InterruptionSubmit'. Built-in roles that grant it: Space Owner, Project Deployer. Assign one of these roles to the API key user, or add 'InterruptionSubmit' to their existing role.","code":403,"missingPermission":"InterruptionSubmit","suggestedRoles":["Space Owner","Project Deployer"],"errorKind":null,"fieldErrors":null}""");
    }

    private Task RaiseInterruptionsAsync(int taskId, int deploymentId, int count) => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        for (var i = 1; i <= count; i++) await repository.InsertAsync(new DeploymentInterruption { ServerTaskId = taskId, DeploymentId = deploymentId, InterruptionType = InterruptionType.ManualIntervention, StepDisplayOrder = i, StepName = $"pinned-step-{i}", ActionName = $"pinned-action-{i}", MachineName = string.Empty, SpaceId = 1 }).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
    });
}
