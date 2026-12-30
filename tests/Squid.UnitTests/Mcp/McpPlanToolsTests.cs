using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Squid.Api.Mcp;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// The plan tools through the invoker's real pipeline: a curated plan tool previews its command as a one-operation plan and never sends the
/// command; a preview answers how to apply it; the apply always carries an idempotency key and never takes the agent's word for how a plan was
/// confirmed; a plan that needs confirmation is asked about through MRTR when the request allows it (a sealed request state), otherwise answered
/// with its summary for a resend; an answer counts only with a state sealed to this caller and token, and a no runs nothing.
/// </summary>
public class McpPlanToolsTests
{
    private const string Token = "sqp1.the-plan-token";

    private readonly McpTestHost _host = new();

    // ── Previews ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(McpTools.PlanCreateProject, "Project_CreateProject")]
    [InlineData(McpTools.PlanCreateRelease, "Release_CreateRelease")]
    [InlineData(McpTools.PlanDeploy, "Deployment_CreateDeployment")]
    [InlineData(McpTools.PlanPublish, "BuiltInPackage_PublishPackage")]
    [InlineData(McpTools.PlanCreateTrigger, "ProjectTrigger_CreateProjectTrigger")]
    public async Task ACuratedPlanTool_SendsAOneOperationPreview_OfItsCommand_NeverTheCommand(string tool, string operationId)
    {
        await _host.CallAsync(tool, McpToolInvokerTests.SampleArguments(tool));

        var preview = _host.Mediator.Sent.Single().ShouldBeOfType<CreatePlanRequest>();

        preview.Operations.Single().OperationId.ShouldBe(operationId);
        preview.Operations.Single().Ref.ShouldBe(McpArguments.PlannedOperationRef, "every operation of a plan has a ref");
        _host.CallContext.DeclaredCredentials[preview].ShouldBeNull("a preview is a read and carries no key");
    }

    [Fact]
    public async Task ACuratedPlanTool_BindsTheCommandsArguments_AndTheSpaceToThePlan()
    {
        await _host.CallAsync(McpTools.PlanDeploy, new { releaseId = 7, environmentId = 8, spaceId = 3 });

        var preview = (CreatePlanRequest)_host.Mediator.Sent.Single();
        var body = preview.Operations.Single().Body!.Value;

        preview.SpaceId.ShouldBe(3);
        body.GetProperty("releaseId").GetInt32().ShouldBe(7);
        body.GetProperty("environmentId").GetInt32().ShouldBe(8);
    }

    // The publish tool takes the command's arguments by their names; packageId and version are its route values, the rest its body.
    [Fact]
    public async Task ThePublishPlanTool_BindsThePackageAndItsBody_AndTheSpaceToThePlan()
    {
        await _host.CallAsync(McpTools.PlanPublish, McpToolInvokerTests.SampleArguments(McpTools.PlanPublish));

        var preview = (CreatePlanRequest)_host.Mediator.Sent.Single();
        var operation = preview.Operations.Single();
        var body = operation.Body!.Value;

        preview.SpaceId.ShouldBe(3);
        (operation.RouteValues["packageId"].ToString(), operation.RouteValues["version"].ToString()).ShouldBe(("Acme.Web", "1.2.3"));
        body.GetProperty("environmentId").GetInt32().ShouldBe(8);
        body.GetProperty("targetRoles")[0].GetString().ShouldBe("web");
        body.GetProperty("inputs").GetProperty("hostPort").GetString().ShouldBe("8080");
    }

    [Fact]
    public async Task PreviewPlan_SendsTheOperationsAsGiven_AReferenceStaysAReference()
    {
        var reference = new JsonObject { ["$ref"] = "env", ["path"] = "/id" };

        await _host.CallAsync(McpTools.PreviewPlan, new { operations = new object[] { new { @ref = "env", operationId = "Environment_CreateEnvironment", body = new { name = "a" } }, new { @ref = "upd", operationId = "Environment_UpdateEnvironment", routeValues = new { id = reference } } } });

        var preview = (CreatePlanRequest)_host.Mediator.Sent.Single();

        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(preview.Operations[1].RouteValues!["id"]), reference).ShouldBeTrue();
    }

    [Fact]
    public async Task APreviewWithAToken_SaysHowToApplyIt_WithTheExactArguments()
    {
        _host.Mediator.Answer = _ => new PlanDto { Token = Token, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10), Risk = ChangeRisk.High, RequiresConfirmation = true };

        var result = await _host.CallAsync(McpTools.PlanDeploy, new { releaseId = 7, environmentId = 8, spaceId = 1 });
        var structured = Structured(result);
        var sent = (CreatePlanRequest)_host.Mediator.Sent.Single();

        result.IsError.ShouldBe(false);
        structured["applyWith"]!["token"]!.GetValue<string>().ShouldBe(Token);
        structured["applyWith"]!["spaceId"]!.GetValue<int>().ShouldBe(1);
        JsonNode.DeepEquals(structured["applyWith"]!["operations"], JsonSerializer.SerializeToNode(sent.Operations, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull })).ShouldBeTrue();
        structured["nextStep"]!.GetValue<string>().ShouldContain("squid_apply_plan");
        structured["nextStep"]!.GetValue<string>().ShouldContain("confirm");
        Text(result).ShouldContain("applyWith");
    }

    [Fact]
    public async Task ABlockedPreview_SaysFixTheBlockers_AndOffersNoApply()
    {
        var structured = Structured(await _host.CallAsync(McpTools.PreviewPlan, McpToolInvokerTests.SampleArguments(McpTools.PreviewPlan)));

        structured["applyWith"].ShouldBeNull();
        structured["nextStep"]!.GetValue<string>().ShouldContain("blockers");
    }

    // ── Apply: key and confirmation method ──────────────────────────────────

    [Fact]
    public async Task Apply_WithoutAKey_CarriesTheKeyDerivedFromTheToken()
    {
        await _host.CallAsync(McpTools.ApplyPlan, ApplyArguments());

        var apply = (ApplyPlanCommand)_host.Mediator.Sent.Single();

        _host.CallContext.DeclaredCredentials[apply].IdempotencyKey.ShouldBe(McpIdempotencyKeys.DefaultFor(Token));
        _host.CallContext.DeclaredCredentials[apply].AppliedPlanId.ShouldBeNull("only the plan driver ever sets it");
    }

    [Fact]
    public async Task Apply_WithAKey_CarriesThatKey()
    {
        await _host.CallAsync(McpTools.ApplyPlan, ApplyArguments(idempotencyKey: "mine-1"));

        _host.CallContext.DeclaredCredentials[_host.Mediator.Sent.Single()].IdempotencyKey.ShouldBe("mine-1");
    }

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("plan-1", null, "plan-1", McpConfirmation.Resend)]
    [InlineData("plan-1", "elicitation", "plan-1", McpConfirmation.Resend)]
    [InlineData(null, "harness-prompt", null, null)]
    [InlineData("   ", null, null, null)]
    public async Task Apply_TheConfirmationMethodIsTheServers_NeverTheArguments(string confirmedPlanId, string claimed, string sentPlanId, string recorded)
    {
        await _host.CallAsync(McpTools.ApplyPlan, ApplyArguments(confirmedPlanId, claimed: claimed));

        var apply = (ApplyPlanCommand)_host.Mediator.Sent.Single();

        apply.ConfirmedPlanId.ShouldBe(sentPlanId);
        apply.ConfirmationMethod.ShouldBe(recorded);
    }

    // A client the server can ask is always asked: the model's own confirmedPlanId never confirms there (the person may have said no to the server).
    [Fact]
    public async Task OnAClientThatCanBeAsked_AConfirmedPlanIdFromTheModel_IsIgnored_AndThePersonIsAsked()
    {
        var confirmation = Confirmation();

        _host.Mediator.OnSend = m => { if (string.IsNullOrEmpty(((ApplyPlanCommand)m).ConfirmedPlanId)) throw new PlanConfirmationRequiredException(confirmation); };

        await Should.ThrowAsync<InputRequiredException>(() => _host.CallAsync(McpTools.ApplyPlan, new McpToolRequest(McpTestHost.Arguments(ApplyArguments("plan-1")), CanElicit: true)));

        var apply = (ApplyPlanCommand)_host.Mediator.Sent.Single();

        apply.ConfirmedPlanId.ShouldBeNull();
        apply.ConfirmationMethod.ShouldBeNull();
    }

    // ── Apply: retries ──────────────────────────────────────────────────────

    [Fact]
    public async Task AReusedDerivedKey_IsARetryOfAnAppliedPlan_ItsNextStepSaysNotToApplyAgain()
    {
        _host.Mediator.Throw = new Squid.Core.Services.Idempotency.Exceptions.IdempotencyKeyReusedException("ApplyPlanCommand");

        var derived = Structured(await _host.CallAsync(McpTools.ApplyPlan, ApplyArguments()));
        var given = Structured(await _host.CallAsync(McpTools.ApplyPlan, ApplyArguments(idempotencyKey: "mine-1")));

        derived["nextStep"]!.GetValue<string>().ShouldBe(McpNextSteps.AlreadyApplied);
        given["nextStep"]!.GetValue<string>().ShouldContain("new idempotencyKey");
    }

    [Theory]
    [InlineData(Squid.Message.Enums.Plans.PlanApplyStatus.Applied, "squid_wait_task")]
    [InlineData(Squid.Message.Enums.Plans.PlanApplyStatus.Failed, "new idempotencyKey")]
    [InlineData(Squid.Message.Enums.Plans.PlanApplyStatus.PartiallyApplied, "new idempotencyKey")]
    [InlineData(Squid.Message.Enums.Plans.PlanApplyStatus.Interrupted, "new idempotencyKey")]
    public async Task AnApplyResult_SaysWhatToDoNext_ResumingWithANewKey(Squid.Message.Enums.Plans.PlanApplyStatus status, string nextStep)
    {
        _host.Mediator.Answer = _ => new ApplyPlanResultDto { PlanId = "plan-1", Status = status };

        var result = await _host.CallAsync(McpTools.ApplyPlan, ApplyArguments());

        result.IsError.ShouldBe(false);
        Structured(result)["nextStep"]!.GetValue<string>().ShouldContain(nextStep);
        Structured(result)["data"]!["status"]!.GetValue<string>().ShouldBe(status.ToString());
    }

    // ── Apply: confirmation required ────────────────────────────────────────

    [Fact]
    public async Task ConfirmationRequired_WithoutElicitation_IsAToolError_WithTheSummary_AndHowToResend()
    {
        _host.Mediator.Throw = new PlanConfirmationRequiredException(Confirmation());

        var result = await _host.CallAsync(McpTools.ApplyPlan, ApplyArguments());
        var structured = Structured(result);

        result.IsError.ShouldBe(true);
        structured["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        structured["code"]!.GetValue<int>().ShouldBe(409);
        structured["data"]!["planId"]!.GetValue<string>().ShouldBe("plan-1");
        structured["nextStep"]!.GetValue<string>().ShouldContain("confirmedPlanId \"plan-1\"");
        Text(result).ShouldContain("Deploy a release to an environment.");
        Text(result).ShouldContain("touches protected environment Production (#9)");
    }

    // The client's answer would not count, so the person would be asked for nothing, again and again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatOnlyAnApprovalInSquidConfirms_IsNeverAskedThroughTheClient(bool canElicit)
    {
        var confirmation = Confirmation();
        confirmation.OnlyInSquid = true;
        _host.Mediator.Throw = new PlanConfirmationRequiredException(confirmation);

        var result = await _host.CallAsync(McpTools.ApplyPlan, new McpToolRequest(McpTestHost.Arguments(ApplyArguments()), CanElicit: canElicit));

        Structured(result)["nextStep"]!.GetValue<string>().ShouldBe(McpNextSteps.ApproveInSquid);
        Text(result).ShouldContain("Deploy a release to an environment.");
    }

    [Fact]
    public async Task ConfirmationRequired_WithElicitation_AsksThroughMrtr_WithASealedState()
    {
        var confirmation = Confirmation();

        _host.Mediator.Throw = new PlanConfirmationRequiredException(confirmation);

        var asked = await Should.ThrowAsync<InputRequiredException>(() => _host.CallAsync(McpTools.ApplyPlan, new McpToolRequest(McpTestHost.Arguments(ApplyArguments()), CanElicit: true)));

        var question = asked.Result.InputRequests![McpConfirmation.InputKey].ElicitationParams!;
        var state = _host.States.Open(asked.Result.RequestState, new McpRequestStateCaller(7, 12), Token, DateTimeOffset.UtcNow);

        question.Message.ShouldContain("Deploy a release to an environment.");
        question.RequestedSchema!.Properties.Keys.ShouldBe([McpConfirmation.InputKey]);
        question.RequestedSchema.Properties[McpConfirmation.InputKey].ShouldBeOfType<ElicitRequestParams.BooleanSchema>();
        state.PlanId.ShouldBe("plan-1");
        state.ExpiresAt.ShouldBe(confirmation.ExpiresAt.ToUnixTimeSeconds(), "the state lives as long as the plan token");
    }

    [Fact]
    public async Task AnAcceptedAnswer_WithItsState_AppliesThePlan_AsConfirmedByElicitation()
    {
        await _host.CallAsync(McpTools.ApplyPlan, Answered(Seal(), Accept(true)));

        var apply = (ApplyPlanCommand)_host.Mediator.Sent.Single();

        apply.ConfirmedPlanId.ShouldBe("plan-1");
        apply.ConfirmationMethod.ShouldBe(McpConfirmation.Elicitation);
        _host.CallContext.DeclaredCredentials[apply].IdempotencyKey.ShouldBe(McpIdempotencyKeys.DefaultFor(Token));
    }

    [Theory]
    [InlineData("decline", null, "decline")]
    [InlineData("cancel", null, "cancel")]
    [InlineData("accept", false, "unconfirmed")]
    [InlineData("accept", null, "unconfirmed")]
    public async Task AnAnswerThatDoesNotConfirm_AppliesNothing_AndIsNoError(string action, bool? confirm, string answer)
    {
        var result = await _host.CallAsync(McpTools.ApplyPlan, Answered(Seal(), Answer(action, confirm)));
        var data = Structured(result)["data"]!;

        result.IsError.ShouldBe(false);
        data["status"]!.GetValue<string>().ShouldBe("NotApplied");
        data["reason"]!.GetValue<string>().ShouldBe("declined");
        data["answer"]!.GetValue<string>().ShouldBe(answer);
        data["planId"]!.GetValue<string>().ShouldBe("plan-1");
        _host.Mediator.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAnswerWithoutAnyResponse_IsACancel()
    {
        var result = await _host.CallAsync(McpTools.ApplyPlan, Answered(Seal(), null));

        Structured(result)["data"]!["answer"]!.GetValue<string>().ShouldBe("cancel");
        _host.Mediator.Sent.ShouldBeEmpty();
    }

    public static IEnumerable<object[]> BadStates() =>
    [
        ["forged", "sqm1.eyJ2IjoxfQ.c2lnbmF0dXJl"],
        ["another key's", McpTestHost.StatesFor("another-jwt-key").Seal(Payload())],
        ["expired", McpTestHost.StatesFor(McpTestHost.JwtKey).Seal(Payload(expiresAt: DateTimeOffset.UtcNow.AddSeconds(-1)))],
        ["another user's", McpTestHost.StatesFor(McpTestHost.JwtKey).Seal(Payload(userId: 8))],
        ["another API key's", McpTestHost.StatesFor(McpTestHost.JwtKey).Seal(Payload(apiKeyId: 13))],
        ["a session's", McpTestHost.StatesFor(McpTestHost.JwtKey).Seal(Payload(apiKeyId: null))],
        ["another token's", McpTestHost.StatesFor(McpTestHost.JwtKey).Seal(Payload(token: "sqp1.another"))],
        ["a plan token", "sqp1.eyJ2IjoxfQ.c2lnbmF0dXJl"]
    ];

    [Theory]
    [MemberData(nameof(BadStates))]
    public async Task AnAnswerWithABadState_IsRequestStateInvalid_AndAppliesNothing(string what, string state)
    {
        var result = await _host.CallAsync(McpTools.ApplyPlan, Answered(state, Accept(true)));
        var structured = Structured(result);

        result.IsError.ShouldBe(true, what);
        structured["errorKind"]!.GetValue<string>().ShouldBe("RequestStateInvalid");
        structured["code"]!.GetValue<int>().ShouldBe(400);
        structured["nextStep"]!.GetValue<string>().ShouldContain("squid_apply_plan again");
        _host.Mediator.Sent.ShouldBeEmpty();
    }

    // An answer that came back is never asked about again: the server asks at most once per call.
    [Fact]
    public async Task ConfirmationRequired_AfterAnAnswer_IsNotAskedAgain()
    {
        _host.Mediator.Throw = new PlanConfirmationRequiredException(Confirmation());

        var result = await _host.CallAsync(McpTools.ApplyPlan, Answered(Seal(), Accept(true)) with { CanElicit = true });

        result.IsError.ShouldBe(true);
        Structured(result)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
    }

    [Fact]
    public async Task ARequestStateOnARead_IsIgnored()
    {
        var result = await _host.CallAsync(McpTools.ListProjects, new McpToolRequest(null, RequestState: "garbage", InputResponses: Accept(true)));

        result.IsError.ShouldBe(false);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static object ApplyArguments(string confirmedPlanId = null, string idempotencyKey = null, string claimed = null) => new Dictionary<string, object>
    {
        ["token"] = Token,
        ["operations"] = new[] { new { operationId = "Deployment_CreateDeployment", body = new { releaseId = 7, environmentId = 8 } } },
        ["confirmedPlanId"] = confirmedPlanId,
        ["idempotencyKey"] = idempotencyKey,
        ["confirmationMethod"] = claimed
    }.Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value);

    private static McpToolRequest Answered(string state, IDictionary<string, InputResponse> responses) => new(McpTestHost.Arguments(ApplyArguments()), RequestState: state, InputResponses: responses);

    private string Seal() => _host.States.Seal(Payload());

    private static McpRequestStatePayload Payload(int userId = 7, int? apiKeyId = 12, string token = Token, DateTimeOffset? expiresAt = null) => new() { PlanId = "plan-1", UserId = userId, ApiKeyId = apiKeyId, TokenHash = McpRequestStateCodec.TokenHash(token), ExpiresAt = (expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(10)).ToUnixTimeSeconds() };

    private static IDictionary<string, InputResponse> Accept(bool confirm) => Answer("accept", confirm);

    private static IDictionary<string, InputResponse> Answer(string action, bool? confirm) => new Dictionary<string, InputResponse> { [McpConfirmation.InputKey] = InputResponse.FromElicitResult(new ElicitResult { Action = action, Content = confirm == null ? null : new Dictionary<string, JsonElement> { [McpConfirmation.InputKey] = JsonSerializer.SerializeToElement(confirm.Value) } }) };

    private static PlanConfirmationDto Confirmation() => new()
    {
        PlanId = "plan-1",
        Risk = ChangeRisk.High,
        ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()),
        Operations = [new PlanOperationSummaryDto { OperationId = "Deployment_CreateDeployment", Summary = "Deploy a release to an environment.", Risk = ChangeRisk.High, RiskReasons = [new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = 9, EnvironmentName = "Production" }] }]
    };

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
