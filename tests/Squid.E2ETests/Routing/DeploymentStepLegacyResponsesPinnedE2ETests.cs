using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of DeploymentStepController over HTTP through the real API host on a fresh, isolated Postgres database —
/// steps created, read, updated, reordered (and an incomplete reorder), deleted, missing ids, a permission denial — compared with what the
/// unmodified controller on main answered to the same script (captured once and pinned here). Only the deprecation headers a migration adds,
/// the per-request <c>X-Correlation-ID</c> value and write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class DeploymentStepLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<DeploymentStepLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<DeploymentStepLegacyResponsesPinnedE2ETests> _fixture;

    public DeploymentStepLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<DeploymentStepLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        var project = await PinnedProject.CreateAsync(_fixture, owner, "pinned-project");

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript(project.ProcessId));
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript(project.ProcessId));
    }

    private static IEnumerable<LegacyPin> OwnerScript(int processId)
    {
        yield return new LegacyPin("GET", $"/api/deployment-steps/list?processId={processId}&pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"steps":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/create", $"{{\"processId\":{processId},\"step\":{Step("first")}}}", Ok + """ {"data":{"id":1,"processId":1,"stepOrder":1,"name":"first","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":1,"propertyName":"Squid.Step.Note","propertyValue":"first"}],"actions":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/create", $"{{\"processId\":{processId},\"step\":{Step("second")}}}", Ok + """ {"data":{"id":2,"processId":1,"stepOrder":2,"name":"second","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":2,"propertyName":"Squid.Step.Note","propertyValue":"second"}],"actions":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployment-steps/detail/1", null, Ok + """ {"data":{"id":1,"processId":1,"stepOrder":1,"name":"first","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":1,"propertyName":"Squid.Step.Note","propertyValue":"first"}],"actions":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployment-steps/detail/987654", null, Ok + """ {"msg":"DeploymentStep 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/update", $"{{\"id\":1,\"step\":{Step("renamed")}}}", Ok + """ {"data":{"id":1,"processId":1,"stepOrder":1,"name":"renamed","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":1,"propertyName":"Squid.Step.Note","propertyValue":"renamed"}],"actions":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/update", $"{{\"id\":987654,\"step\":{Step("missing")}}}", Ok + """ {"msg":"DeploymentStep 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/reorder", $"{{\"processId\":{processId},\"stepOrders\":[{{\"stepId\":2,\"stepOrder\":1}},{{\"stepId\":1,\"stepOrder\":2}}]}}", Ok + """ {"data":[{"id":2,"processId":1,"stepOrder":1,"name":"second","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":2,"propertyName":"Squid.Step.Note","propertyValue":"second"}],"actions":[]},{"id":1,"processId":1,"stepOrder":2,"name":"renamed","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":1,"propertyName":"Squid.Step.Note","propertyValue":"renamed"}],"actions":[]}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/reorder", $"{{\"processId\":{processId},\"stepOrders\":[{{\"stepId\":2,\"stepOrder\":1}}]}}", Ok + """ {"msg":"StepOrders must include all steps for process 1. Expected: [2, 1], Got: [2]","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/deployment-steps/list?processId={processId}&pageIndex=1&pageSize=1", null, Ok + """ {"data":{"count":2,"steps":[{"id":2,"processId":1,"stepOrder":1,"name":"second","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":2,"propertyName":"Squid.Step.Note","propertyValue":"second"}],"actions":[]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/delete", "{\"ids\":[2,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/deployment-steps/list?processId={processId}", null, Ok + """ {"data":{"count":1,"steps":[{"id":1,"processId":1,"stepOrder":1,"name":"renamed","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":1,"propertyName":"Squid.Step.Note","propertyValue":"renamed"}],"actions":[]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript(int processId)
    {
        yield return new LegacyPin("GET", "/api/deployment-steps/detail/1", null, Ok + """ {"data":{"id":1,"processId":1,"stepOrder":1,"name":"renamed","stepType":"Action","condition":"Success","startTrigger":"StartAfterPrevious","packageRequirement":"LetSquidDecide","isDisabled":false,"isRequired":true,"createdDate":"<timestamp>","properties":[{"id":0,"stepId":1,"propertyName":"Squid.Step.Note","propertyValue":"renamed"}],"actions":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/create", $"{{\"processId\":{processId},\"step\":{Step("denied")}}}", Ok + """ {"msg":"Permission denied: ProcessEdit. Permission ProcessEdit not granted to user Missing permission 'ProcessEdit'. Built-in roles that grant it: Space Owner, Project Contributor, Agent Publisher. Assign one of these roles to the API key user, or add 'ProcessEdit' to their existing role.","code":403,"missingPermission":"ProcessEdit","suggestedRoles":["Space Owner","Project Contributor","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/reorder", $"{{\"processId\":{processId},\"stepOrders\":[{{\"stepId\":1,\"stepOrder\":1}}]}}", Ok + """ {"msg":"Permission denied: ProcessEdit. Permission ProcessEdit not granted to user Missing permission 'ProcessEdit'. Built-in roles that grant it: Space Owner, Project Contributor, Agent Publisher. Assign one of these roles to the API key user, or add 'ProcessEdit' to their existing role.","code":403,"missingPermission":"ProcessEdit","suggestedRoles":["Space Owner","Project Contributor","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-steps/delete", "{\"ids\":[1]}", Ok + """ {"msg":"Permission denied: ProcessEdit. Permission ProcessEdit not granted to user Missing permission 'ProcessEdit'. Built-in roles that grant it: Space Owner, Project Contributor, Agent Publisher. Assign one of these roles to the API key user, or add 'ProcessEdit' to their existing role.","code":403,"missingPermission":"ProcessEdit","suggestedRoles":["Space Owner","Project Contributor","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
    }

    private static string Step(string name) => $"{{\"name\":\"{name}\",\"stepType\":\"Action\",\"condition\":\"Success\",\"startTrigger\":\"StartAfterPrevious\",\"packageRequirement\":\"LetSquidDecide\",\"isRequired\":true,\"properties\":[{{\"propertyName\":\"Squid.Step.Note\",\"propertyValue\":\"{name}\"}}],\"actions\":[]}}";
}
