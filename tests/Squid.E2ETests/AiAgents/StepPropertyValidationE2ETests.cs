using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: step writes validated against the action type specs, over HTTP through the production API host (JWT and API-key
/// authentication, canonical and legacy routes, the Mediator pipe with validation and the AI-agent gate, the plan preview's dry run) on a
/// TestServer over a real, isolated Postgres database. An AI agent's invalid step is refused with a field error per issue, naming the nearest
/// valid key, whether it is previewed in a plan or sent directly; a person's (JWT) or a User key's is saved as it always was, an alias type
/// stored as its canonical type and the issues answered as <c>warnings</c> on the canonical route only: the legacy route's body is unchanged.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class StepPropertyValidationE2ETests : IClassFixture<ApiHostE2EFixture<StepPropertyValidationE2ETests>>, IAsyncLifetime
{
    private const string Plans = "/api/v2/plans";
    private const string CreateStep = "DeploymentStep_CreateDeploymentStep";

    private readonly ApiHostE2EFixture<StepPropertyValidationE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _agent;
    private PinnedProject _project;

    public StepPropertyValidationE2ETests(ApiHostE2EFixture<StepPropertyValidationE2ETests> fixture)
    {
        _fixture = fixture;
    }

    private string Steps => $"/api/v2/deployment-processes/{_project.ProcessId}/steps";

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agent = _owner with { ApiKey = await CreateKeyAsync(ApiKeyKind.AiAgent) };
        _project = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"specs-{Guid.NewGuid():N}");

        // Medium changes go direct (with an idempotency key) in this space, so an agent's update reaches the step service itself.
        // A system administrator is no member of the space, so it names the space in the body.
        var administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        var policy = await new RoutingCaller(administrator.Jwt, administrator.ApiKey).SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, "/api/v2/spaces/agent-policy", new { spaceId = 1, agentAccess = 1, mediumRiskMode = 2 }, spaceId: null);

        policy.Status.ShouldBe(HttpStatusCode.OK, policy.Raw);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── An AI agent: refused, precisely ─────────────────────────────────────

    [Fact]
    public async Task AgentPlan_InvalidStep_IsBlocked_WithAFieldErrorPerIssue_NamingTheNearestKey()
    {
        var answer = await PlanAsync(_agent, Plan("bad", InvalidStep()));

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);

        var operation = answer.Data!["operations"]![0]!;
        var blockers = operation["blockers"]!.AsArray().Select(b => (Code: b!["code"]!.GetValue<string>(), Field: b["field"]!.GetValue<string>(), Message: b["message"]!.GetValue<string>())).ToList();

        operation["outcome"]!.GetValue<int>().ShouldBe(2, answer.Raw);
        blockers.ShouldAllBe(b => b.Code == "ValidationFailed");
        blockers.Select(b => b.Field).ShouldBe(["Step.Actions[0].ActionType", "Step.Actions[1].Properties[1].PropertyName", "Step.Actions[1].Properties[2].PropertyValue"], answer.Raw);
        blockers[0].Message.ShouldBe("'Squid.ManualIntervention' is another name for 'Squid.Manual'; send 'Squid.Manual'.");
        blockers[1].Message.ShouldBe("Squid.Script does not read 'Squid.Action.Script.Sytnax'. Did you mean 'Squid.Action.Script.Syntax'?");
        blockers[2].Message.ShouldBe("Squid.Action.Script.Syntax takes one of Bash, PowerShell, Python, not 'Ruby'.");
        answer.Data["token"].ShouldBeNull();
    }

    [Fact]
    public async Task AgentPlan_ValidStep_IsReady_ValuesInAnotherCaseIncluded()
    {
        var answer = await PlanAsync(_agent, Plan("good", Step("good", Action("Squid.Script", ("Squid.Action.Script.ScriptBody", "echo hi"), ("Squid.Action.Script.Syntax", "bash")))));

        answer.Data!["operations"]![0]!["outcome"]!.GetValue<int>().ShouldBe(1, answer.Raw);
    }

    [Fact]
    public async Task AgentDirectCall_InvalidStep_Is400_WithFieldErrors_AndSavesNothing()
    {
        var answer = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Steps, new { step = InvalidStep() });

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
        answer.Body!["fieldErrors"]!.AsArray().Select(e => e!["field"]!.GetValue<string>()).ShouldBe(["Step.Actions[0].ActionType", "Step.Actions[1].Properties[1].PropertyName", "Step.Actions[1].Properties[2].PropertyValue"], answer.Raw);
        (await StepNamesAsync()).ShouldNotContain("invalid");
    }

    // ── Anyone else: saved, with warnings on the canonical route ────────────

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PersonOrUserKey_InvalidStep_IsSaved_AliasAsCanonical_WithWarningsOnTheCanonicalRoute(Credential credential)
    {
        var answer = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Steps, new { step = InvalidStep() });

        answer.Status.ShouldBe(HttpStatusCode.Created, answer.Raw);
        Types(answer.Data!).ShouldBe(["Squid.Manual", "Squid.Script"]);
        Keys(answer.Data!["actions"]![1]!).ShouldBe(["Squid.Action.Script.ScriptBody", "Squid.Action.Script.Sytnax", "Squid.Action.Script.Syntax"], ignoreOrder: true, "every property is saved as sent");

        var warnings = answer.Body!["warnings"]!.AsArray().Select(w => (Field: w!["field"]!.GetValue<string>(), Key: w["key"]?.GetValue<string>(), Message: w["message"]!.GetValue<string>())).ToList();

        warnings.Select(w => (w.Field, w.Key)).ShouldBe([("Step.Actions[1].Properties[1].PropertyName", "Squid.Action.Script.Sytnax"), ("Step.Actions[1].Properties[2].PropertyValue", "Squid.Action.Script.Syntax")], answer.Raw);
        warnings[0].Message.ShouldContain("Did you mean 'Squid.Action.Script.Syntax'?");
    }

    [Fact]
    public async Task LegacyRoute_SavesTheSameWay_AndItsBodyCarriesNoWarnings()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/deployment-steps/create", new { processId = _project.ProcessId, step = InvalidStep() });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Code.ShouldBe(200, answer.Raw);
        Types(answer.Data!).ShouldBe(["Squid.Manual", "Squid.Script"]);
        answer.Body!.AsObject().Select(p => p.Key).ShouldBe(["data", "msg", "code", "missingPermission", "suggestedRoles", "errorKind", "fieldErrors"], answer.Raw);
    }

    [Fact]
    public async Task PersonUpdate_AliasType_IsStoredCanonical_WithWarnings()
    {
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Steps, new { step = Step("to-update", Action("Squid.Script", ("Squid.Action.Script.ScriptBody", "echo"))) });
        var id = created.Data!["id"]!.GetValue<int>();

        var updated = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Steps}/{id}", new { step = Step("to-update", Action("Squid.Kubernetes.Kustomize", ("Squid.Action.KubernetesKustomize.OverlayPath", "./overlays/prod"), ("Squid.Action.KubernetesContainers.ObjectStatusCheck", "enabled"))) });

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        Types(updated.Data!).ShouldBe(["Squid.KubernetesKustomize"]);
        updated.Body!["warnings"]!.AsArray().Select(w => w!["field"]!.GetValue<string>()).ShouldBe(["Step.Actions[0].Properties[1].PropertyName"], updated.Raw);
    }

    // ── A Json value's shape: the agent refused at the pointer, a person warned ─

    private const string MalformedContainers = "[{\"Name\":\"web\",\"image\":\"nginx:1.27\"}]";

    [Fact]
    public async Task MalformedContainers_AgentIsRefusedAtThePointer_APersonIsSavedWithTheSameWarning()
    {
        var step = Step("containers", Action("Squid.KubernetesDeployContainers", ("Squid.Action.KubernetesContainers.Containers", MalformedContainers)));
        var refused = await _agent.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Steps, new { step });
        var saved = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Steps, new { step });

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        refused.Body!["fieldErrors"]!.AsArray().Select(e => e!["message"]!.GetValue<string>()).ShouldBe(["Squid.Action.KubernetesContainers.Containers at /0/image: is not a key this object takes. Did you mean 'Image'?", "Squid.Action.KubernetesContainers.Containers at /0: needs 'Image'."], ignoreOrder: true, refused.Raw);
        saved.Status.ShouldBe(HttpStatusCode.Created, saved.Raw);
        saved.Body!["warnings"]!.AsArray().Select(w => w!["field"]!.GetValue<string>()).Distinct().ShouldBe(["Step.Actions[0].Properties[0].PropertyValue"], saved.Raw);
    }

    // ── An AI agent updating a step a person made: only what it changes is refused ─

    [Fact]
    public async Task AgentUpdate_SendingBackAPersonsStepUnchanged_IsSaved_WithWarnings()
    {
        var (id, step) = await PersonsUiStepAsync();

        var answer = await AgentSendAsync(HttpMethod.Put, $"{Steps}/{id}", new { step });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Body!["warnings"]!.AsArray().Select(w => w!["key"]!.GetValue<string>()).ShouldBe(["Squid.Action.KubernetesContainers.ObjectStatusCheck", "Squid.Action.EnabledFeatures", "Squid.Action.Package.ScriptFileName"], ignoreOrder: true, answer.Raw);
        Types(answer.Data!).ShouldBe(["Squid.KubernetesDeployContainers", "Squid.TentaclePackage"]);
    }

    [Fact]
    public async Task AgentUpdate_ChangingAKeyThatWasAlreadyWrong_Is400_AndThePlanPreviewShowsTheSameBlocker()
    {
        var (id, step) = await PersonsUiStepAsync();

        SetValue(step, 0, "Squid.Action.KubernetesContainers.ObjectStatusCheck", "legacyWait");

        var direct = await AgentSendAsync(HttpMethod.Put, $"{Steps}/{id}", new { step });
        var preview = await PlanAsync(_agent, new { @ref = "edit", operationId = "DeploymentStep_UpdateDeploymentStep", routeValues = new { processId = _project.ProcessId, id }, body = new { step } });
        var unchanged = await PlanAsync(_agent, new { @ref = "same", operationId = "DeploymentStep_UpdateDeploymentStep", routeValues = new { processId = _project.ProcessId, id }, body = new { step = (await PersonsUiStepAsync(id)).Step } });

        direct.Status.ShouldBe(HttpStatusCode.BadRequest, direct.Raw);

        var field = direct.Body!["fieldErrors"]!.AsArray().ShouldHaveSingleItem()!["field"]!.GetValue<string>();
        var blocker = preview.Data!["operations"]![0]!["blockers"]!.AsArray().ShouldHaveSingleItem()!;

        field.ShouldStartWith("Step.Actions[0].Properties[");
        field.ShouldEndWith("].PropertyValue");
        blocker["code"]!.GetValue<string>().ShouldBe("ValidationFailed");
        blocker["field"]!.GetValue<string>().ShouldBe(field, preview.Raw);
        unchanged.Data!["operations"]![0]!["outcome"]!.GetValue<int>().ShouldBe(1, unchanged.Raw);
    }

    // Containers as an import from an older Octopus mapping left them (keys and types Squid's reader does not take), saved by a person; an
    // agent that only reorders them is not refused for issues the step already had, at whatever index they now sit.
    [Fact]
    public async Task AgentUpdate_ReorderingImportedContainersWithLeftoverIssues_IsSaved_WithWarnings()
    {
        static string Container(string name) => $"{{\"Name\":\"{name}\",\"Image\":\"nginx\",\"IsNew\":true,\"Ports\":[{{\"key\":\"http\",\"value\":80}}]}}";

        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Steps, new { step = Step("imported", Action("Squid.KubernetesDeployContainers", ("Squid.Action.KubernetesContainers.Containers", $"[{Container("a")},{Container("b")}]"))) });
        var id = created.Data!["id"]!.GetValue<int>();
        var step = (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Steps}/{id}")).Data!.DeepClone();

        SetValue(step, 0, "Squid.Action.KubernetesContainers.Containers", $"[{Container("b")},{Container("a")}]");

        var answer = await AgentSendAsync(HttpMethod.Put, $"{Steps}/{id}", new { step });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Body!["warnings"]!.AsArray().Select(w => w!["message"]!.GetValue<string>()).ShouldContain(m => m.StartsWith("Squid.Action.KubernetesContainers.Containers at /1/IsNew: is not a key", StringComparison.Ordinal), answer.Raw);
    }

    // A containers action and a package action as the UI saves them: values and keys the spec does not accept, written by a person (JWT).
    private async Task<(int Id, JsonNode Step)> PersonsUiStepAsync(int? existing = null)
    {
        var id = existing ?? (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Steps, new { step = Step("ui-made", Action("Squid.KubernetesDeployContainers", ("Squid.Action.KubernetesContainers.ObjectStatusCheck", "enabled"), ("Squid.Action.EnabledFeatures", "Squid.Features.Ingress"), ("Squid.Action.KubernetesContainers.Replicas", "2")), Action("Squid.TentaclePackage", ("Squid.Action.Package.FeedId", "1"), ("Squid.Action.Package.PackageId", "app"), ("Squid.Action.Package.ScriptFileName", "deploy.sh"))) })).Data!["id"]!.GetValue<int>();
        var read = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Steps}/{id}");

        return (id, read.Data!.DeepClone());
    }

    private static void SetValue(JsonNode step, int action, string key, string value) => step["actions"]![action]!["properties"]!.AsArray().Single(p => p!["propertyName"]!.GetValue<string>() == key)!["propertyValue"] = value;

    // A direct change by the agent: Medium risk, so it carries an idempotency key.
    private async Task<RoutingAnswer> AgentSendAsync(HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };

        request.Headers.Add("X-API-KEY", _agent.ApiKey);
        request.Headers.Add("X-Space-Id", "1");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", $"spec-{Guid.NewGuid():N}");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    // An alias type, then a Script action with an unknown key (a typo) and an enum value nothing reads.
    private static object InvalidStep() => Step("invalid", Action("Squid.ManualIntervention", ("Squid.Action.Manual.Instructions", "Check")), Action("Squid.Script", ("Squid.Action.Script.ScriptBody", "echo hi"), ("Squid.Action.Script.Sytnax", "Bash"), ("Squid.Action.Script.Syntax", "Ruby")));

    private static object Step(string name, params object[] actions) => new { name, stepType = "Action", condition = "Success", startTrigger = "StartAfterPrevious", packageRequirement = "LetSquidDecide", properties = Array.Empty<object>(), actions };

    private static object Action(string actionType, params (string Key, string Value)[] properties) => new { name = $"{actionType}-action", actionType, properties = properties.Select(p => new { propertyName = p.Key, propertyValue = p.Value }).ToArray() };

    private object Plan(string reference, object step) => new { @ref = reference, operationId = CreateStep, routeValues = new { processId = _project.ProcessId }, body = new { step } };

    private Task<RoutingAnswer> PlanAsync(RoutingCaller caller, params object[] operations) => caller.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, Plans, new { operations });

    private static List<string> Types(JsonNode step) => step["actions"]!.AsArray().Select(a => a!["actionType"]!.GetValue<string>()).ToList();

    private static List<string> Keys(JsonNode action) => action["properties"]!.AsArray().Select(p => p!["propertyName"]!.GetValue<string>()).ToList();

    private async Task<List<string>> StepNamesAsync()
    {
        var list = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Steps);

        return list.Data!["items"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ToList();
    }

    private async Task<string> CreateKeyAsync(ApiKeyKind kind)
    {
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"step specs e2e {Guid.NewGuid():N}", kind = (int)kind });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }
}
