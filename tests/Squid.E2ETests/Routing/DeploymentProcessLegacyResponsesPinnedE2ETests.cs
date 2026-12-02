using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of DeploymentProcessController over HTTP through the real API host on a fresh, isolated Postgres
/// database — a project's process with one step, missing ids — compared with what the unmodified controller on main answered to the same
/// script (captured once and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and
/// write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class DeploymentProcessLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<DeploymentProcessLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<DeploymentProcessLegacyResponsesPinnedE2ETests> _fixture;

    public DeploymentProcessLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<DeploymentProcessLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var project = await PinnedProject.CreateAsync(_fixture, owner, "pinned-project");

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript(project));
    }

    private static IEnumerable<LegacyPin> OwnerScript(PinnedProject project)
    {
        var step = $"{{\"processId\":{project.ProcessId},\"step\":{{\"name\":\"pinned-step\",\"stepType\":\"Action\",\"condition\":\"Success\",\"startTrigger\":\"StartAfterPrevious\",\"packageRequirement\":\"LetSquidDecide\",\"properties\":[],\"actions\":[]}}}}";

        yield return new LegacyPin("POST", "/api/deployment-steps/create", step, Ok + """ {"data":{"id":1,"processId":1,"stepOrder":1,"name":"pinned-step","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":false,"createdDate":"<timestamp>","properties":[],"actions":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/deployment-processes/list?projectId={project.ProjectId}&spaceId=1&pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":1,"deploymentProcesses":[{"id":1,"version":1,"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3,"steps":[{"id":1,"processId":1,"stepOrder":1,"name":"pinned-step","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":false,"createdDate":"<timestamp>","properties":[],"actions":[]}]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployment-processes/list", null, Ok + """ {"data":{"count":0,"deploymentProcesses":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/deployment-processes/detail/{project.ProcessId}", null, Ok + """ {"data":{"deploymentProcess":{"id":1,"version":1,"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3,"steps":[{"id":1,"processId":1,"stepOrder":1,"name":"pinned-step","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":false,"createdDate":"<timestamp>","properties":[],"actions":[]}]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployment-processes/detail/987654", null, Ok + """ {"msg":"DeploymentProcess 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/deployment-processes/{project.ProjectId}/package-references", null, Ok + """ {"data":{"packageReferences":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/deployment-processes/{project.ProjectId}/package-references?channelId=987654", null, Ok + """ {"data":{"packageReferences":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployment-processes/987654/package-references", null, Ok + """ {"data":{"packageReferences":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
