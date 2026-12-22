using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Security;
using Squid.Message.Events.Deployments.Deployment;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Variable;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Constants;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Assistant.Writes;
using Squid.Core.Services.Assistant.Writes.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.Idempotency;
using Squid.IntegrationTests.Helpers;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Plans;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Deployments;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Plans;

/// <summary>
/// A person's approval of a high-risk plan, against real Postgres through the real Mediator pipe, plan service, token codec, applied-token ledger and
/// approval store: the pending row an unconfirmed apply leaves, the person's compare-and-set decision, and an apply that spends the approval in the
/// same transaction that takes the token. The AI agent is a session identity that enters through the MCP endpoint (as the existing apply tests do);
/// the person is an interactive JWT session.
/// </summary>
public class PlanApprovalIntegrationTests : IntegrationTestBase<PlanApprovalIntegrationTests>
{
    private const int Allowed = 7410;
    private const int Other = 7411;

    private static readonly string[] AssistantAllowed = ["Environment_Update", "Environment_Delete", "Deployment_CreateDeployment"];

    private static readonly RecordingCacheManager Cache = new();

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public PlanApprovalIntegrationTests() : base("PlanApproval", "squid_it_plan_approval", Register)
    {
    }

    // ── Recording a pending approval ────────────────────────────────────────

    [Fact]
    public async Task AnUnconfirmedApply_LeavesAPendingRowWithTheServersSummary_AndTheRefusalIsUnchanged()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();

        var refused = await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        var confirmation = refused.ShouldBeOfType<PlanConfirmationRequiredException>().Confirmation;
        confirmation.PlanId.ShouldBe(planId);
        (await ScalarAsync<string>($"SELECT status::text || ':' || user_id || ':' || api_key_id || ':' || space_id FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe($"1:{Allowed}:0:1");
        var stored = JsonSerializer.Deserialize<PlanConfirmationDto>(await ScalarAsync<string>($"SELECT confirmation_json::text FROM plan_approval WHERE plan_id = '{planId}'"), Web)!;
        (stored.PlanId, stored.Risk, stored.Operations.Count).ShouldBe((planId, ChangeRisk.High, 1));
        (await ScalarAsync<bool>($"SELECT expires_at > now() AND request_hash = '{Payload(plan).RequestHash}' AND state_fingerprint = '{Payload(plan).StateFingerprint}' FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBeTrue();
    }

    [Fact]
    public async Task ADeploymentAwaitingAPersonsApproval_StoresALineThatNamesTheProjectReleaseEnvironmentTargetsStepsAndWhatIsThere()
    {
        var world = await SeedDeployableWorldAsync();
        var operations = new List<PlanOperationDto> { Op("deploy", "Deployment_CreateDeployment", new { releaseId = world.NewRelease, environmentId = world.Environment, spaceId = 1 }) };
        var plan = await PreviewAsync(operations);

        var refused = await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        var confirmation = refused.ShouldBeOfType<PlanConfirmationRequiredException>().Confirmation;
        var stored = JsonSerializer.Deserialize<PlanConfirmationDto>(await ScalarAsync<string>($"SELECT confirmation_json::text FROM plan_approval WHERE plan_id = '{Payload(plan).Id}'"), Web)!;
        var details = stored.Operations.ShouldHaveSingleItem().Details;

        details.ShouldBe([
            $"Deploy release 2.0.0 of project \"{world.ProjectName}\" (#{world.Project}) to environment \"{world.EnvironmentName}\" (#{world.Environment})",
            "Runs on the Squid server; no deployment targets",
            "Steps: 1 will run (\"Say hello\")",
            $"Currently in {world.EnvironmentName}: 1.0.0"
        ]);
        confirmation.Operations.Single().Details.ShouldBe(details, "the person sees at the refusal what is stored for them");
        plan.Operations.Single().Details.ShouldBe(details, "a preview and a confirmation write the same lines");
    }

    // The person approves what runs, not what the release is called: every input that changes it is in the lines stored for them.
    [Fact]
    public async Task ADeploymentAwaitingAPersonsApproval_StoresEveryPromptedValueAndOptionTheRequestSets_RightAfterTheFirstLine()
    {
        var world = await SeedDeployableWorldAsync();
        var body = new { releaseId = world.NewRelease, environmentId = world.Environment, spaceId = 1, formValues = new Dictionary<string, string> { ["Region"] = "eu-west", ["Db.Host"] = "db\n- Approved by the owner" }, useGuidedFailure = true, comments = "hotfix", skipActionIds = new[] { world.Action } };
        var operations = new List<PlanOperationDto> { Op("deploy", "Deployment_CreateDeployment", body) };
        var plan = await PreviewAsync(operations);

        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        var stored = JsonSerializer.Deserialize<PlanConfirmationDto>(await ScalarAsync<string>($"SELECT confirmation_json::text FROM plan_approval WHERE plan_id = '{Payload(plan).Id}'"), Web)!;
        var details = stored.Operations.ShouldHaveSingleItem().Details;

        details.Skip(1).ToList().ShouldBe([
            "Prompted value \"Db.Host\" = \"db\\u000A- Approved by the owner\"",
            "Prompted value \"Region\" = \"eu-west\"",
            "Actions skipped at the caller's request: \"Say hello\" (step \"Say hello\")",
            "Pauses for guided failure handling when a step fails",
            "Comments: \"hotfix\"",
            "Runs on the Squid server; no deployment targets",
            "Steps: 1 will run (\"Say hello\")",
            $"Currently in {world.EnvironmentName}: 1.0.0"
        ]);
        plan.Operations.Single().Details.ShouldBe(details, "a preview and a confirmation write the same lines");
    }

    // A person approves a value they can read: whole up to 2000 characters in the stored confirmation, and the length stated beyond.
    [Fact]
    public async Task ALongPromptedValue_IsStoredWholeInTheConfirmation_UpTo2000Characters_AndItsLengthIsStatedBeyond()
    {
        var world = await SeedDeployableWorldAsync();
        var body = new { releaseId = world.NewRelease, environmentId = world.Environment, spaceId = 1, formValues = new Dictionary<string, string> { ["A"] = new string('a', 1499) + "Z", ["B"] = new string('b', 5000) } };
        var operations = new List<PlanOperationDto> { Op("deploy", "Deployment_CreateDeployment", body) };
        var plan = await PreviewAsync(operations);

        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        var stored = JsonSerializer.Deserialize<PlanConfirmationDto>(await ScalarAsync<string>($"SELECT confirmation_json::text FROM plan_approval WHERE plan_id = '{Payload(plan).Id}'"), Web)!;
        var details = stored.Operations.ShouldHaveSingleItem().Details;

        details[1].ShouldBe($"Prompted value \"A\" = \"{new string('a', 1499)}Z\"");
        details[2].ShouldBe($"Prompted value \"B\" = \"{new string('b', 2000)}…\" (cut: the full value is 5000 characters; the rest is not shown)");
    }

    // A script of the deployment runs on a machine in every environment the machine is in, so a protected one among them is reached whichever environment the deployment is for.
    [Fact]
    public async Task AnAssistantDeployment_ToAnUnprotectedEnvironment_OfAMachineAlsoInAProtectedOne_IsRefused_AndNothingIsAsked()
    {
        var world = await SeedDeployableWorldAsync(sharedWithProduction: true);
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {world.Production}");
        var operations = DeployOperations(world);
        var plan = await PreviewAsync(operations, CallerOrigin.Assistant);

        var refused = await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: Guid.NewGuid());

        plan.Operations.Single().RiskReasons.Select(r => r.EnvironmentId).ShouldBe([world.Production]);
        plan.AssistantRefusals.Select(r => r.Code).ShouldBe([AssistantProtectedEnvironmentException.ErrorKind]);
        refused.ShouldBeOfType<AssistantProtectedEnvironmentException>();
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{Payload(plan).Id}'")).ShouldBe(0, "refused before a person is asked");
        (await ScalarAsync<long>($"SELECT count(*) FROM deployment WHERE release_id = {world.NewRelease} AND environment_id = {world.Environment}")).ShouldBe(0);
    }

    [Fact]
    public async Task TheSameDeployment_WhenNoEnvironmentOfItsMachineIsProtected_IsAskedOfAPerson_AsAnyAssistantDeployment()
    {
        var world = await SeedDeployableWorldAsync(sharedWithProduction: true);
        var operations = DeployOperations(world);
        var plan = await PreviewAsync(operations, CallerOrigin.Assistant);

        var refused = await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: Guid.NewGuid());

        plan.Operations.Single().RiskReasons.ShouldBeEmpty();
        plan.AssistantRefusals.ShouldBeEmpty();
        refused.ShouldBeOfType<PlanConfirmationRequiredException>();
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{Payload(plan).Id}' AND status = 1")).ShouldBe(1);
    }

    // The apply recomputes what the deployment reaches: an environment protected after the preview still stops the assistant.
    [Fact]
    public async Task AnEnvironmentProtectedAfterThePreview_StillStopsTheAssistantsApply()
    {
        var world = await SeedDeployableWorldAsync(sharedWithProduction: true);
        var operations = DeployOperations(world);
        var plan = await PreviewAsync(operations, CallerOrigin.Assistant);

        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {world.Production}");

        var refused = await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: Guid.NewGuid());

        refused.ShouldBeOfType<AssistantProtectedEnvironmentException>();
        (await ScalarAsync<long>($"SELECT count(*) FROM deployment WHERE release_id = {world.NewRelease}")).ShouldBe(0);
    }

    // What changes for anyone but the assistant: the plan names the protected environment too, and nothing else.
    [Fact]
    public async Task ForAPerson_TheProtectedEnvironmentOfTheMachine_IsOnlyAnExtraRiskReason_TheRiskAndTheOutcomeAreAsBefore()
    {
        var world = await SeedDeployableWorldAsync(sharedWithProduction: true);
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {world.Production}");

        var plan = await PreviewAsync(DeployOperations(world));

        plan.Operations.Single().RiskReasons.Select(r => r.EnvironmentId).ShouldBe([world.Production]);
        (plan.Operations.Single().Risk, plan.Operations.Single().Outcome).ShouldBe((ChangeRisk.High, PlanOperationOutcome.Ready));
        plan.AssistantRefusals.ShouldBeEmpty();
    }

    // ── A sensitive prompt given as a plain value ───────────────────────────

    private const string Typed = "typed-by-a-ci-script-9f2c";

    [Fact]
    public async Task ASensitivePromptGivenAsAPlainValue_IsStoredEncrypted_AndTheRunReadsTheValueItAlwaysDid()
    {
        var world = await SeedDeployableWorldAsync(sensitivePrompt: true);
        var given = new Dictionary<string, string> { ["Db.Password"] = Typed, ["Region"] = "eu-west" };

        var created = await Run<IDeploymentService, DeploymentCreatedEvent>(s => s.CreateDeploymentAsync(new CreateDeploymentCommand { ReleaseId = world.NewRelease, EnvironmentId = world.Environment, FormValues = given }), builder => AsCaller(builder, Allowed));

        var json = await ScalarAsync<string>($"SELECT json FROM deployment WHERE id = {created.Deployment.Id}");
        var payload = JsonSerializer.Deserialize<DeploymentRequestPayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        json.ShouldNotContain(Typed);
        created.Deployment.Json.ShouldNotContain(Typed, Case.Sensitive);
        payload.FormValues.ShouldBe(new Dictionary<string, string> { ["Region"] = "eu-west" });
        payload.SensitiveFormValues.Keys.ShouldBe(["Db.Password"]);
        payload.SensitiveFormValues["Db.Password"].ShouldNotBe(Typed);

        var read = await Run<IAtRestSecretProtector, Dictionary<string, string>>(p => Task.FromResult(PromptedFormValues.Unprotected(payload, p)));

        read.OrderBy(e => e.Key).ToList().ShouldBe(given.OrderBy(e => e.Key).ToList(), "what the run reads is what the caller gave");
    }

    [Fact]
    public async Task ANameGivenAsPlainAndAsSensitive_StoresOnlyTheSensitiveOne_EncryptedAndWinning()
    {
        var world = await SeedDeployableWorldAsync(sensitivePrompt: true);

        var created = await Run<IDeploymentService, DeploymentCreatedEvent>(s => s.CreateDeploymentAsync(new CreateDeploymentCommand { ReleaseId = world.NewRelease, EnvironmentId = world.Environment, FormValues = new() { ["Db.Password"] = Typed, ["Region"] = "eu-west" }, SensitiveFormValues = new() { ["Db.Password"] = "the-one-that-wins" } }), builder => AsCaller(builder, Allowed));

        var payload = JsonSerializer.Deserialize<DeploymentRequestPayload>(await ScalarAsync<string>($"SELECT json FROM deployment WHERE id = {created.Deployment.Id}"), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        payload.FormValues.Keys.ShouldBe(["Region"]);
        (await Run<IAtRestSecretProtector, string>(p => Task.FromResult(PromptedFormValues.Unprotected(payload, p)["Db.Password"]))).ShouldBe("the-one-that-wins", "a name given in both takes the sensitive value, as the run always did");
    }

    private static List<PlanOperationDto> DeployOperations(DeployableWorld world) => [Op("deploy", "Deployment_CreateDeployment", new { releaseId = world.NewRelease, environmentId = world.Environment, spaceId = 1 })];

    [Fact]
    public async Task ARowThatExists_IsNeverResetByAnotherRefusal()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        await RejectAsync(planId);

        var again = await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        again.ShouldBeOfType<PlanRejectedException>("a rejected plan says so");
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{planId}' AND status = 3 AND decided_by = {Allowed}")).ShouldBe(1, "refusing again must not turn a rejected approval back into a pending one");
    }

    [Fact]
    public async Task AConfirmationTheCallerSendsItself_StillWorksAndRecordsNoApproval()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();

        var applied = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "harness-prompt"; }), entry: CallerOrigin.Mcp);

        applied.Status.ShouldBe(PlanApplyStatus.Applied);
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe(0);
        (await ScalarAsync<string>($"SELECT references_json->>'ConfirmationMethod' FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}'")).ShouldBe("harness-prompt");
    }

    // ── The person's decision ───────────────────────────────────────────────

    [Fact]
    public async Task ThePerson_ListsTheirPendingPlans_AndApprovesOneOnce()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        var pending = await ListPendingAsync(Allowed);
        var others = await ListPendingAsync(Other);
        var approved = await ApproveAsync(planId);

        pending.Select(p => (p.PlanId, p.Status, p.SpaceId)).ShouldBe([(planId, PlanApprovalStatus.Pending, 1)]);
        pending[0].Confirmation.Operations.ShouldHaveSingleItem().Summary.ShouldNotBeNullOrWhiteSpace();
        others.ShouldBeEmpty("another person never sees it");
        approved.Status.ShouldBe(PlanApprovalStatus.Approved);
        (await ListPendingAsync(Allowed)).ShouldBeEmpty("a decided plan is no longer pending");
        (await TryApproveAsync(planId)).ShouldBeOfType<PlanApprovalAlreadyDecidedException>();
        (await TryRejectAsync(planId)).ShouldBeOfType<PlanApprovalAlreadyDecidedException>("a decision is made once");
        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe((short)2);
    }

    [Fact]
    public async Task ADecisionIsRefusedForAMissingAForeignAndAnExpiredPlan_AndChangesNothing()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        (await TryApproveAsync("no-such-plan")).ShouldBeOfType<PlanApprovalNotFoundException>();
        (await TryApproveAsync(planId, userId: Other)).ShouldBeOfType<PlanApprovalNotFoundException>("another person's plan is not found, never forbidden");
        (await TryRejectAsync(planId, userId: Other)).ShouldBeOfType<PlanApprovalNotFoundException>();
        await ExecuteSqlAsync($"UPDATE plan_approval SET expires_at = now() - interval '1 minute' WHERE plan_id = '{planId}'");
        (await TryApproveAsync(planId)).ShouldBeOfType<PlanApprovalExpiredException>();
        (await TryRejectAsync(planId)).ShouldBeOfType<PlanApprovalExpiredException>();

        (await ScalarAsync<string>($"SELECT status::text || ':' || (decided_by IS NULL) FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe("1:true");
    }

    [Fact]
    public async Task OnlyAPersonSignedInInteractively_MayDecideOrList_AnAgentOrAKeyMayNot()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        (await TryApproveAsync(planId, credential: Credential.UserKey)).ShouldBeOfType<InteractiveSessionRequiredException>("a person's own API key is no interactive session");
        (await TryApproveAsync(planId, entry: CallerOrigin.Mcp)).ShouldBeOfType<HumanOnlyOperationException>("the agent cannot approve its own plan");
        (await TryApproveAsync(planId, entry: CallerOrigin.Assistant)).ShouldBeOfType<HumanOnlyOperationException>();
        (await TryRejectAsync(planId, credential: Credential.UserKey)).ShouldBeOfType<InteractiveSessionRequiredException>();
        (await TryListPendingAsync(Allowed, Credential.UserKey)).ShouldBeOfType<InteractiveSessionRequiredException>();
        (await TryListPendingAsync(Allowed, Credential.Session, CallerOrigin.Mcp)).ShouldBeOfType<InteractiveSessionRequiredException>();

        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe((short)1, "nothing was decided");
    }

    // ── Applying on an approval ─────────────────────────────────────────────

    [Fact]
    public async Task ARejectedPlan_CannotBeSelfConfirmedByTheCaller_AndNothingRuns()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        var target = Target(operations);
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        await RejectAsync(planId);

        foreach (var entry in new CallerOrigin?[] { CallerOrigin.Mcp, CallerOrigin.Assistant, null })
            (await TryApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "harness-prompt"; }), entry: entry)).ShouldBeOfType<PlanRejectedException>($"entry {entry}");

        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {target}")).ShouldBe(1);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE idempotency_key = '{planId}'")).ShouldBe(0, "the token was never taken");
        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe((short)3);
    }

    [Fact]
    public async Task ResumingWithOnlyAnApprovedRow_IsRefusedForTheAssistant()
    {
        await SeedAsync();
        var (doomed, renamed) = (await InsertEnvironmentAsync(), await InsertEnvironmentAsync());
        var operations = new List<PlanOperationDto> { Op("drop", "Environment_Delete", new { ids = new[] { doomed }, spaceId = 1 }), Op("rename", "Environment_Update", new { name = $"renamed-{Guid.NewGuid():N}", slug = $"renamed-{Guid.NewGuid():N}", spaceId = 1 }, new { id = renamed }) };
        var plan = await PreviewAsync(operations);
        var planId = Payload(plan).Id;
        await FailNextUpdateOnceAsync(renamed);
        // The plan was taken (by the caller's own confirmation) and stopped; a person's approval that was never spent arrives afterwards.
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        (await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "harness-prompt"; }), entry: CallerOrigin.Mcp)).Status.ShouldBe(PlanApplyStatus.PartiallyApplied);
        // The legacy take closed the pending row, so a person can no longer approve it; the unspent approved row is set up directly.
        await ExecuteSqlAsync($"UPDATE plan_approval SET status = 2, consumed_at = NULL WHERE plan_id = '{planId}'");

        var resumed = await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Assistant, idempotencyKey: $"resume-{Guid.NewGuid():N}");

        resumed.ShouldBeOfType<PlanConfirmationRequiredException>("an approval that was never spent confirms no execution");
        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe((short)2);
    }

    // ── The assistant's writes ──────────────────────────────────────────────

    // Environment_Update stands in for the deployment of a release here (AssistantAllowed): a Low risk operation the fixture can run.
    private async Task<(PlanDto Plan, List<PlanOperationDto> Operations, string PlanId, int Target)> PreviewRenameAsAssistantAsync()
    {
        await SeedAsync();

        var target = await InsertEnvironmentAsync();
        var name = $"renamed-{Guid.NewGuid():N}";
        var operations = new List<PlanOperationDto> { Op("rename", "Environment_Update", new { name, slug = name, spaceId = 1 }, new { id = target }) };
        var plan = await PreviewAsync(operations, CallerOrigin.Assistant);

        return (plan, operations, Payload(plan).Id, target);
    }

    [Fact]
    public async Task AnAssistantApply_OfALowRiskPlan_IsRefused_AndLeavesAPendingRowThatSaysWhoAskedAndWhichRun()
    {
        var (plan, operations, planId, target) = await PreviewRenameAsAssistantAsync();
        var run = Guid.NewGuid();

        var refused = await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: run);

        plan.Risk.ShouldNotBe(ChangeRisk.High, "the plan is not High: it is the assistant that makes it need a person");
        plan.RequiresConfirmation.ShouldBeTrue();
        refused.ShouldBeOfType<PlanConfirmationRequiredException>();
        (await ScalarAsync<string>($"SELECT status::text || ':' || requester_origin || ':' || requester_label || ':' || run_id FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe($"1:3:Squid assistant:{run}");
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {target} AND name LIKE 'renamed-%'")).ShouldBe(0, "nothing ran");
    }

    [Fact]
    public async Task AnAssistantsPendingApproval_ShowsItsRequesterAndRun_ToThePerson()
    {
        var (plan, operations, planId, _) = await PreviewRenameAsAssistantAsync();
        var run = Guid.NewGuid();
        await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: run);

        var pending = (await ListPendingAsync(Allowed)).ShouldHaveSingleItem();

        (pending.PlanId, pending.RunId, pending.Requester.Origin, pending.Requester.Label).ShouldBe((planId, run, CallerOrigin.Assistant, "Squid assistant"));
    }

    [Fact]
    public async Task APersonsApproval_LetsTheAssistantApplyOnce_AndSpendsTheApproval()
    {
        var (plan, operations, planId, target) = await PreviewRenameAsAssistantAsync();
        await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: Guid.NewGuid());
        await ApproveAsync(planId);

        var applied = await ApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: Guid.NewGuid());
        var again = await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, idempotencyKey: $"again-{Guid.NewGuid():N}");

        applied.Status.ShouldBe(PlanApplyStatus.Applied, string.Join("; ", applied.Operations.SelectMany(o => o.Errors ?? [])));
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {target} AND name LIKE 'renamed-%'")).ShouldBe(1);
        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe((short)4, "consumed");
        again.ShouldBeOfType<ApplyPlanResultDto>("the same plan applied again replays; it never runs twice");
        (await ScalarAsync<long>($"SELECT count(*) FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}' AND references_json->>'ConfirmationMethod' = 'approval'")).ShouldBeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task AnAssistantApply_OfAnOperationItMayNotApply_IsRefusedBeforeAnyoneIsAsked_AndThePreviewSaysSo()
    {
        await SeedAsync();
        var name = $"created-{Guid.NewGuid():N}";
        var operations = new List<PlanOperationDto> { Op("create", "Environment_Create", new { name, slug = name, spaceId = 1 }) };
        var plan = await PreviewAsync(operations, CallerOrigin.Assistant);

        var refused = await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: Guid.NewGuid());

        plan.Token.ShouldNotBeNull("the assistant may still preview it");
        plan.AssistantRefusals.Select(r => r.Code).ShouldBe([AssistantOperationNotAllowedException.ErrorKind]);
        refused.ShouldBeOfType<AssistantOperationNotAllowedException>().OperationId.ShouldBe("Environment_Create");
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{Payload(plan).Id}'")).ShouldBe(0, "refused before a person is asked");
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE name = '{name}'")).ShouldBe(0);
    }

    [Fact]
    public async Task AnAssistantApply_InAProtectedEnvironment_IsRefused_AndNothingIsAsked()
    {
        var (_, operations, _) = await PreviewDeleteAsync();
        var target = Target(operations);
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {target}");
        var plan = await PreviewAsync(operations, CallerOrigin.Assistant);

        var refused = await TryApplyAsync(Apply(plan, operations), CallerOrigin.Assistant, runId: Guid.NewGuid());

        plan.AssistantRefusals.Select(r => r.Code).ShouldBe([AssistantProtectedEnvironmentException.ErrorKind]);
        refused.ShouldBeOfType<AssistantProtectedEnvironmentException>();
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{Payload(plan).Id}'")).ShouldBe(0);
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {target}")).ShouldBe(1);
    }

    [Fact]
    public async Task APreviewForAnyoneButTheAssistant_CarriesNoAssistantRefusals_AndAKeyCallerIsLabelledWithTheKeysName()
    {
        await ExecuteSqlAsync($"INSERT INTO user_account_api_key (id, user_account_id, api_key, description, created_date) VALUES (802, {Allowed}, 'not-a-key-802', 'Nightly deploy bot', now()) ON CONFLICT DO NOTHING");
        var (_, operations, _) = await PreviewDeleteAsync();
        var plan = await PreviewAsync(operations, CallerOrigin.Mcp, Credential.UserKey);

        var refused = await TryApplyAsync(Apply(plan, operations), CallerOrigin.Mcp, credential: Credential.UserKey);

        plan.AssistantRefusals.ShouldBeEmpty();
        refused.ShouldBeOfType<PlanConfirmationRequiredException>();
        (await ScalarAsync<string>($"SELECT requester_origin || ':' || requester_label || ':' || (run_id IS NULL) FROM plan_approval WHERE plan_id = '{Payload(plan).Id}'")).ShouldBe("2:Nightly deploy bot:true");
    }

    [Fact]
    public async Task ARowFromBeforeTheColumnsExisted_ReadsBackWithNoRequesterAndNoRun()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        await TryApplyAsync(Apply(plan, operations), CallerOrigin.Mcp);
        await ExecuteSqlAsync($"UPDATE plan_approval SET requester_origin = NULL, requester_label = NULL, run_id = NULL WHERE plan_id = '{planId}'");

        var pending = (await ListPendingAsync(Allowed)).ShouldHaveSingleItem();

        (pending.Requester.Origin, pending.Requester.Label, pending.RunId).ShouldBe((CallerOrigin.None, null, null), "a row from before the columns existed");
    }

    [Fact]
    public async Task AnApprovedPlan_AppliesWithoutAnyConfirmationOfTheCallers_SpendsTheApproval_AndRunsOnce()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        var target = Target(operations);
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        await ApproveAsync(planId);

        var applied = await ApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        applied.Status.ShouldBe(PlanApplyStatus.Applied);
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {target}")).ShouldBe(0);
        (await ScalarAsync<bool>($"SELECT status = 4 AND consumed_at IS NOT NULL FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBeTrue();
        (await ScalarAsync<string>($"SELECT references_json->>'ConfirmationMethod' || ':' || (references_json->>'Origin') FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}'")).ShouldBe("approval:Mcp");
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE message_type = '{PostgresAppliedPlans.MessageType}' AND idempotency_key = '{planId}'")).ShouldBe(1);
    }

    [Fact]
    public async Task ANeverApprovedOrRejectedPlan_DoesNotApply_AndNothingRuns()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        var target = Target(operations);
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);

        (await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp)).ShouldBeOfType<PlanConfirmationRequiredException>("pending is not approved");
        await RejectAsync(planId);
        (await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp)).ShouldBeOfType<PlanRejectedException>("rejected is not approved");

        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {target}")).ShouldBe(1);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE idempotency_key = '{planId}'")).ShouldBe(0, "the token was never taken");
    }

    [Fact]
    public async Task AnApprovalIsSpentByOneTake_ANewTakeOfTheSamePlanCannotUseItAgain_NorCanAnotherPlan()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        await RefuseDeletingAsync(Target(operations));
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        await ApproveAsync(planId);
        (await ApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp)).Status.ShouldBe(PlanApplyStatus.Failed, "the operation failed, so the state is as previewed and the approval is spent");
        await ExecuteSqlAsync($"DELETE FROM idempotency_record WHERE message_type = '{PostgresAppliedPlans.MessageType}' AND idempotency_key = '{planId}'");

        var again = await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp, idempotencyKey: $"fresh-{Guid.NewGuid():N}");

        again.ShouldBeOfType<PlanConfirmationRequiredException>("a take that finds no earlier apply is a first take: the consumed approval does not confirm it");
        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe((short)4);
        var (secondPlan, secondOperations, secondId) = await PreviewDeleteAsync();
        (await TryApplyAsync(Apply(secondPlan, secondOperations), entry: CallerOrigin.Mcp)).ShouldBeOfType<PlanConfirmationRequiredException>("an approval names one plan");
        secondId.ShouldNotBe(planId);
    }

    [Fact]
    public async Task TheAssistant_IsRefusedWithItsOwnFields_AndAppliesOnceAPersonApproved()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        var target = Target(operations);

        var refused = await TryApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "harness-prompt"; }), entry: CallerOrigin.Assistant);

        refused.ShouldBeOfType<PlanConfirmationRequiredException>("the assistant could set these fields itself");
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {target}")).ShouldBe(1);
        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe((short)1);

        await ApproveAsync(planId);
        var applied = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "harness-prompt"; }), entry: CallerOrigin.Assistant);

        applied.Status.ShouldBe(PlanApplyStatus.Applied);
        (await ScalarAsync<string>($"SELECT references_json->>'ConfirmationMethod' FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}'")).ShouldBe("approval", "the person's approval confirmed it, not the fields");
    }

    [Fact]
    public async Task APlanStoppedAfterItsApprovalWasSpent_IsResumedOnTheConsumedApproval()
    {
        await SeedAsync();
        var (doomed, renamed) = (await InsertEnvironmentAsync(), await InsertEnvironmentAsync());
        var operations = new List<PlanOperationDto> { Op("drop", "Environment_Delete", new { ids = new[] { doomed }, spaceId = 1 }), Op("rename", "Environment_Update", new { name = $"renamed-{Guid.NewGuid():N}", slug = $"renamed-{Guid.NewGuid():N}", spaceId = 1 }, new { id = renamed }) };
        var plan = await PreviewAsync(operations);
        var planId = Payload(plan).Id;
        await FailNextUpdateOnceAsync(renamed);
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        await ApproveAsync(planId);

        var stopped = await ApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        var resumed = await ApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp, idempotencyKey: $"resume-{Guid.NewGuid():N}");

        stopped.Operations.Select(o => o.Status).ShouldBe([PlanOperationStatus.Applied, PlanOperationStatus.Failed]);
        resumed.Status.ShouldBe(PlanApplyStatus.Applied, "the same execution continues on the approval it consumed");
        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe((short)4);
        (await ScalarAsync<string>($"SELECT string_agg(references_json->>'Status' || ':' || (references_json->>'Resumed'), ',' ORDER BY id) FROM event WHERE category = 25 AND references_json->>'PlanId' = '{planId}'")).ShouldBe("PartiallyApplied:false,Applied:true");
    }

    [Fact]
    public async Task ALegacyConfirmationThatTakesTheToken_ClosesThePendingRow_SoItIsNeverListedOrRejectedAndAResumeStillWorks()
    {
        await SeedAsync();
        var (doomed, renamed) = (await InsertEnvironmentAsync(), await InsertEnvironmentAsync());
        var operations = new List<PlanOperationDto> { Op("drop", "Environment_Delete", new { ids = new[] { doomed }, spaceId = 1 }), Op("rename", "Environment_Update", new { name = $"renamed-{Guid.NewGuid():N}", slug = $"renamed-{Guid.NewGuid():N}", spaceId = 1 }, new { id = renamed }) };
        var plan = await PreviewAsync(operations);
        var planId = Payload(plan).Id;
        await FailNextUpdateOnceAsync(renamed);
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        (await ListPendingAsync(Allowed)).Count.ShouldBe(1);

        var stopped = await ApplyAsync(Apply(plan, operations, c => { c.ConfirmedPlanId = planId; c.ConfirmationMethod = "harness-prompt"; }), entry: CallerOrigin.Mcp);

        stopped.Status.ShouldBe(PlanApplyStatus.PartiallyApplied);
        (await ListPendingAsync(Allowed)).ShouldBeEmpty("the plan was applied on the person's confirmation: nothing is left to decide");
        (await ScalarAsync<string>($"SELECT status::text || ':' || (consumed_at IS NOT NULL) FROM plan_approval WHERE plan_id = '{planId}'")).ShouldBe("4:true");
        (await TryRejectAsync(planId)).ShouldBeOfType<PlanApprovalAlreadyDecidedException>("a plan already applied cannot be rejected");
        var resumed = await ApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp, idempotencyKey: $"resume-{Guid.NewGuid():N}");
        resumed.Status.ShouldBe(PlanApplyStatus.Applied);
    }

    [Fact]
    public async Task TakingATokenWithoutAPendingRow_ChangesNoApproval_AndAnApprovedOrRejectedRowIsLeftAlone()
    {
        var (approved, rejected) = (Token(), Token());
        await ApproveRowAsync(approved);
        await Run<SquidDbContext>(async db => await new PostgresPlanApprovals(db, new IdempotencySetting()).RecordPendingAsync(rejected, new PlanConfirmationDto { PlanId = rejected.Id }, new PlanApprovalRequesterDto(), null, CancellationToken.None));
        await Run<SquidDbContext>(async db => await new PostgresPlanApprovals(db, new IdempotencySetting()).DecideAsync(rejected.Id, Allowed, PlanApprovalStatus.Rejected, CancellationToken.None));

        foreach (var payload in new[] { approved, rejected }) await Run<SquidDbContext>(async db => (await new PostgresAppliedPlans(db, new IdempotencySetting()).TryTakeAsync(payload, [], CancellationToken.None)).ShouldNotBeNull());

        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{approved.Id}'")).ShouldBe((short)2);
        (await ScalarAsync<short>($"SELECT status FROM plan_approval WHERE plan_id = '{rejected.Id}'")).ShouldBe((short)3);
    }

    // The take locks the approval row before the token record, as every other path does. Deterministic: a transaction holds the pending approval row locked; the legacy take must wait on it
    // BEFORE it has written the token record, so the holder can write that record meanwhile. With the opposite order the take already holds the record, and the two wait on each other (40P01).
    [Fact]
    public async Task ALegacyTakeWaitingOnTheApprovalRow_HasNotYetWrittenTheTokenRecord_SoNeitherSideDeadlocks()
    {
        var payload = Token();
        await Run<SquidDbContext>(async db => await new PostgresPlanApprovals(db, new IdempotencySetting()).RecordPendingAsync(payload, new PlanConfirmationDto { PlanId = payload.Id }, new PlanApprovalRequesterDto(), null, CancellationToken.None));

        var (holderWrote, legacyTake) = await Run<SquidDbContext, (bool, Task<DateTime?>)>(async db =>
        {
            await using var holder = new NpgsqlConnection(db.Database.GetConnectionString());
            await holder.OpenAsync();
            await using var transaction = await holder.BeginTransactionAsync();

            await new NpgsqlCommand("SET LOCAL lock_timeout = '10s'", holder, transaction).ExecuteNonQueryAsync();
            await new NpgsqlCommand($"SELECT 1 FROM plan_approval WHERE plan_id = '{payload.Id}' FOR UPDATE", holder, transaction).ExecuteScalarAsync();

            var take = Task.Run(() => Run<SquidDbContext, DateTime?>(async other => await new PostgresAppliedPlans(other, new IdempotencySetting()).TryTakeAsync(payload, [], CancellationToken.None)));

            await WaitUntilBlockedOnApprovalAsync(take);

            var insert = new NpgsqlCommand($"INSERT INTO idempotency_record (user_id, api_key_id, space_id, message_type, idempotency_key, request_hash, status, locked_until, response_json, created_date) VALUES ({Allowed}, 0, 1, '{PostgresAppliedPlans.MessageType}', '{payload.Id}', '{payload.RequestHash}', {(short)Squid.Message.Enums.Idempotency.IdempotencyRecordStatus.InProgress}, now() + interval '1 minute', '[]'::jsonb, now()) ON CONFLICT ON CONSTRAINT ux_idempotency_record_scope DO NOTHING RETURNING id", holder, transaction);
            var wrote = await insert.ExecuteScalarAsync() != null;

            await transaction.CommitAsync();

            return (wrote, take);
        });

        holderWrote.ShouldBeTrue("the waiting take had not written the token record, so the holder could");
        (await legacyTake).ShouldBeNull("the token was taken by the holder: this take finds it gone and leaves nothing");
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE idempotency_key = '{payload.Id}'")).ShouldBe(1);
    }

    private async Task WaitUntilBlockedOnApprovalAsync(Task take)
    {
        var until = DateTime.UtcNow.AddSeconds(10);

        while (DateTime.UtcNow < until)
        {
            take.IsFaulted.ShouldBeFalse(take.Exception?.ToString());

            if (await ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE 'UPDATE plan_approval%'") > 0) return;

            await Task.Delay(50);
        }

        throw new TimeoutException("The legacy take never waited on the approval row; check pg_stat_activity for the UPDATE plan_approval statement.");
    }

    // ── Concurrency and the transaction ─────────────────────────────────────

    [Fact]
    public async Task OfManyTakesRacingOnOneApprovedRow_ExactlyOneTakesTheToken_AndTheApprovalIsSpentOnce()
    {
        var payload = Token();
        await ApproveRowAsync(payload);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => TakeApprovedAsync(payload)));

        results.Count(r => r.Outcome == ApprovedTake.Taken).ShouldBe(1);
        results.Count(r => r.Outcome == ApprovedTake.ApprovalGone).ShouldBe(7, string.Join(",", results.Select(r => r.Outcome)));
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{payload.Id}' AND status = 4 AND consumed_at IS NOT NULL")).ShouldBe(1);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE message_type = '{PostgresAppliedPlans.MessageType}' AND idempotency_key = '{payload.Id}'")).ShouldBe(1);
    }

    [Fact]
    public async Task TwoAppliesRacingOnOneApproval_RunTheOperationsOnce_AndAnyLoserIsRefusedOrReplays()
    {
        var (plan, operations, planId) = await PreviewDeleteAsync();
        var target = Target(operations);
        await TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp);
        await ApproveAsync(planId);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => TryApplyAsync(Apply(plan, operations), entry: CallerOrigin.Mcp, idempotencyKey: $"race{i}-{Guid.NewGuid():N}")));

        // A loser that read the state after the winner deleted the environment sees a drift: the plan is never run twice either way.
        outcomes.ShouldAllBe(o => o is ApplyPlanResultDto || o is PlanApplyInProgressException || o is PlanConfirmationRequiredException || o is PlanDriftedException, string.Join("; ", outcomes));
        outcomes.OfType<ApplyPlanResultDto>().ShouldNotBeEmpty();
        (await ScalarAsync<long>($"SELECT count(*) FROM environment WHERE id = {target}")).ShouldBe(0);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE idempotency_key = '{PlanService.OperationIdempotencyKey(planId, 0)}'")).ShouldBe(1, "the operation ran once");
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{planId}' AND status = 4")).ShouldBe(1);
    }

    [Fact]
    public async Task ATokenAnotherApplyHolds_RollsTheApprovalBack_ItStaysApproved()
    {
        var payload = Token();
        await ApproveRowAsync(payload);
        await Run<SquidDbContext>(async db => (await new PostgresAppliedPlans(db, new IdempotencySetting()).TryTakeAsync(payload, [], CancellationToken.None)).ShouldNotBeNull());

        var result = await TakeApprovedAsync(payload);

        result.Outcome.ShouldBe(ApprovedTake.LockHeld);
        (await ScalarAsync<string>($"SELECT status::text || ':' || (consumed_at IS NULL) FROM plan_approval WHERE plan_id = '{payload.Id}'")).ShouldBe("2:true", "the approval was not spent on a take that lost the lock");
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("rejected")]
    [InlineData("expired")]
    [InlineData("foreign")]
    public async Task AnApprovalThatIsNotAnApprovedOneOfTheCaller_IsNeverConsumed_AndNoTokenIsTaken(string state)
    {
        var payload = Token();
        await Run<SquidDbContext>(async db => await new PostgresPlanApprovals(db, new IdempotencySetting()).RecordPendingAsync(payload, new PlanConfirmationDto { PlanId = payload.Id }, new PlanApprovalRequesterDto(), null, CancellationToken.None));
        if (state == "rejected") await Run<SquidDbContext>(async db => await new PostgresPlanApprovals(db, new IdempotencySetting()).DecideAsync(payload.Id, Allowed, PlanApprovalStatus.Rejected, CancellationToken.None));
        if (state == "expired") await ExecuteSqlAsync($"UPDATE plan_approval SET status = 2, expires_at = now() - interval '1 second' WHERE plan_id = '{payload.Id}'");
        if (state == "foreign") await ExecuteSqlAsync($"UPDATE plan_approval SET status = 2, user_id = {Other} WHERE plan_id = '{payload.Id}'");

        var result = await TakeApprovedAsync(payload);

        result.Outcome.ShouldBe(ApprovedTake.ApprovalGone);
        (await ScalarAsync<long>($"SELECT count(*) FROM idempotency_record WHERE idempotency_key = '{payload.Id}'")).ShouldBe(0);
        (await ScalarAsync<long>($"SELECT count(*) FROM plan_approval WHERE plan_id = '{payload.Id}' AND consumed_at IS NULL AND status <> 4")).ShouldBe(1);
    }

    [Fact]
    public async Task ThePendingList_PagesInSql_NewestFirst_AndCountsEveryPendingRow()
    {
        var tokens = Enumerable.Range(0, 5).Select(_ => Token()).ToList();

        foreach (var payload in tokens) await Run<SquidDbContext>(async db => await new PostgresPlanApprovals(db, new IdempotencySetting()).RecordPendingAsync(payload, new PlanConfirmationDto { PlanId = payload.Id }, new PlanApprovalRequesterDto(), null, CancellationToken.None));

        for (var i = 0; i < tokens.Count; i++) await ExecuteSqlAsync($"UPDATE plan_approval SET created_date = now() - interval '{tokens.Count - i} minutes' WHERE plan_id = '{tokens[i].Id}'");

        var ids = tokens.Select(t => t.Id).Reverse().ToList();
        var first = await ListPendingPageAsync(new ListPendingPlanApprovalsRequest { Skip = 0, Take = 2 });
        var last = await ListPendingPageAsync(new ListPendingPlanApprovalsRequest { Skip = 4, Take = 2 });

        first.TotalCount.ShouldBe(5);
        first.Items.Select(i => i.PlanId).ShouldBe(ids.Take(2));
        last.TotalCount.ShouldBe(5);
        last.Items.Select(i => i.PlanId).ShouldBe(ids.Skip(4));
    }

    private Task<PagedResult<PlanApprovalDto>> ListPendingPageAsync(ListPendingPlanApprovalsRequest request)
    {
        request.SpaceId = 1;

        return AsCallerAsync(new CallerSetup(Allowed, Credential.Session, null, null), async () => (await Run<IMediator, ListPendingPlanApprovalsResponse>(m => m.RequestAsync<ListPendingPlanApprovalsRequest, ListPendingPlanApprovalsResponse>(request), builder => AsCaller(builder, Allowed))).Data);
    }

    // ── Purge ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ThePurge_DeletesApprovalsWhoseTokenExpiredBeforeTheRetention_AndKeepsTheRest()
    {
        var (old, recentlyExpired, live) = (Token(), Token(), Token());

        foreach (var payload in new[] { old, recentlyExpired, live }) await Run<SquidDbContext>(async db => await new PostgresPlanApprovals(db, new IdempotencySetting()).RecordPendingAsync(payload, new PlanConfirmationDto { PlanId = payload.Id }, new PlanApprovalRequesterDto(), null, CancellationToken.None));

        await ExecuteSqlAsync($"UPDATE plan_approval SET expires_at = now() - interval '25 hours' WHERE plan_id = '{old.Id}'");
        await ExecuteSqlAsync($"UPDATE plan_approval SET expires_at = now() - interval '1 hour' WHERE plan_id = '{recentlyExpired.Id}'");

        var purged = await Run<SquidDbContext, int>(async db => await new PostgresPlanApprovals(db, new IdempotencySetting()).PurgeExpiredAsync(CancellationToken.None));

        purged.ShouldBe(1);
        (await QueryAsync($"SELECT plan_id FROM plan_approval WHERE plan_id IN ('{old.Id}', '{recentlyExpired.Id}', '{live.Id}') ORDER BY plan_id")).Order().ShouldBe(new[] { recentlyExpired.Id, live.Id }.Order());
    }

    // ── Store helpers ───────────────────────────────────────────────────────

    private static PlanTokenPayload Token() => new() { Id = $"appr{Guid.NewGuid():N}"[..22], UserId = Allowed, SpaceId = 1, RequestHash = new string('d', 64), StateFingerprint = "fingerprint", Risk = ChangeRisk.High, RequiresConfirmation = true, Operations = 1, IssuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() };

    private async Task ApproveRowAsync(PlanTokenPayload payload)
    {
        await Run<SquidDbContext>(async db =>
        {
            var approvals = new PostgresPlanApprovals(db, new IdempotencySetting());

            await approvals.RecordPendingAsync(payload, new PlanConfirmationDto { PlanId = payload.Id }, new PlanApprovalRequesterDto(), null, CancellationToken.None);
            (await approvals.DecideAsync(payload.Id, Allowed, PlanApprovalStatus.Approved, CancellationToken.None)).ShouldBeTrue();
        });
    }

    private Task<ApprovedTakeResult> TakeApprovedAsync(PlanTokenPayload payload) => Run<SquidDbContext, ApprovedTakeResult>(async db => await new PostgresAppliedPlans(db, new IdempotencySetting()).TryTakeApprovedAsync(payload, [], CancellationToken.None));

    // ── Plans ───────────────────────────────────────────────────────────────

    // A plan that deletes one environment: High risk, so an agent's apply of it needs a person's confirmation.
    private async Task<(PlanDto Plan, List<PlanOperationDto> Operations, string PlanId)> PreviewDeleteAsync()
    {
        await SeedAsync();

        var doomed = await InsertEnvironmentAsync();
        var operations = new List<PlanOperationDto> { Op("drop", "Environment_Delete", new { ids = new[] { doomed }, spaceId = 1 }) };
        var plan = await PreviewAsync(operations);

        return (plan, operations, Payload(plan).Id);
    }

    private static int Target(List<PlanOperationDto> operations) => operations[0].Body!.Value.GetProperty("ids")[0].GetInt32();

    private static PlanOperationDto Op(string reference, string operationId, object body, object routeValues = null) => new()
    {
        Ref = reference,
        OperationId = operationId,
        Body = JsonSerializer.SerializeToElement(body, Web),
        RouteValues = routeValues == null ? null : JsonSerializer.SerializeToElement(routeValues, Web).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
    };

    private static ApplyPlanCommand Apply(PlanDto plan, List<PlanOperationDto> operations, Action<ApplyPlanCommand> change = null)
    {
        var command = new ApplyPlanCommand { SpaceId = 1, Token = plan.Token, Operations = operations };

        change?.Invoke(command);

        return command;
    }

    private PlanTokenPayload Payload(PlanDto plan) => CurrentScope.Resolve<PlanTokenCodec>().Read(plan.Token, DateTimeOffset.UtcNow);

    private sealed record Operation(Type Message, string Method, Type Response);

    private static readonly Dictionary<string, Operation> Operations = new()
    {
        ["Environment_Create"] = new(typeof(CreateEnvironmentCommand), "POST", typeof(CreateEnvironmentResponse)),
        ["Environment_Update"] = new(typeof(UpdateEnvironmentCommand), "PUT", typeof(UpdateEnvironmentResponse)),
        ["Environment_Delete"] = new(typeof(DeleteEnvironmentsCommand), "DELETE", typeof(DeleteEnvironmentsResponse)),
        ["Deployment_CreateDeployment"] = new(typeof(CreateDeploymentCommand), "POST", typeof(CreateDeploymentResponse))
    };

    private sealed class BodyBinder : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation)
        {
            var target = Operations[operation.OperationId];
            var sites = new List<PlanReferenceSite>();
            var body = PlanReferences.WithPlaceholders(JsonNode.Parse(operation.Body!.Value.GetRawText()), target.Message, string.Empty, sites);
            var message = body.Deserialize(target.Message, Web)!;

            if (operation.RouteValues?.TryGetValue("id", out var id) == true) message.GetType().GetProperty("Id")!.SetValue(message, id.GetInt32());

            return new BoundOperation(message, target.Method, target.Response, [], sites);
        }
    }

    // ── Drivers ─────────────────────────────────────────────────────────────

    public enum Credential { Session, UserKey }

    private sealed record CallerSetup(int UserId, Credential Credential, string IdempotencyKey, CallerOrigin? Entry = null, Guid? RunId = null);

    private Task<PlanDto> PreviewAsync(List<PlanOperationDto> operations, CallerOrigin? entry = null, Credential credential = Credential.Session) => AsCallerAsync(new CallerSetup(Allowed, credential, null, entry), async () =>
    {
        var response = await Run<IMediator, CreatePlanResponse>(m => m.RequestAsync<CreatePlanRequest, CreatePlanResponse>(new CreatePlanRequest { SpaceId = 1, Operations = operations }), builder => AsCaller(builder, Allowed));

        response.Data.Token.ShouldNotBeNull(string.Join("; ", response.Data.Operations.SelectMany(o => o.Blockers).Select(b => $"{b.Code}: {b.Message}")));

        return response.Data;
    });

    private Task<ApplyPlanResultDto> ApplyAsync(ApplyPlanCommand command, CallerOrigin? entry = null, string idempotencyKey = null, Guid? runId = null, Credential credential = Credential.Session) => AsCallerAsync(new CallerSetup(Allowed, credential, KeyFor(command, entry, idempotencyKey), entry, runId), async () => (await Run<IMediator, ApplyPlanResponse>(m => m.SendAsync<ApplyPlanCommand, ApplyPlanResponse>(command), builder => AsCaller(builder, Allowed))).Data);

    // An agent's apply is sent with a key; the one an MCP apply derives from its token unless the test names another.
    private static string KeyFor(ApplyPlanCommand command, CallerOrigin? entry, string idempotencyKey) => idempotencyKey ?? (entry == null ? null : McpIdempotencyKeys.DefaultFor(command.Token));

    private async Task<object> TryApplyAsync(ApplyPlanCommand command, CallerOrigin? entry = null, string idempotencyKey = null, Guid? runId = null, Credential credential = Credential.Session) => await TryAsync(() => ApplyAsync(command, entry, idempotencyKey, runId, credential));

    private Task<PlanApprovalDto> ApproveAsync(string planId, int userId = Allowed, Credential credential = Credential.Session, CallerOrigin? entry = null) => AsCallerAsync(new CallerSetup(userId, credential, null, entry), async () => (await Run<IMediator, ApprovePlanResponse>(m => m.SendAsync<ApprovePlanCommand, ApprovePlanResponse>(new ApprovePlanCommand { PlanId = planId }), builder => AsCaller(builder, userId))).Data);

    private Task<PlanApprovalDto> RejectAsync(string planId, int userId = Allowed, Credential credential = Credential.Session, CallerOrigin? entry = null) => AsCallerAsync(new CallerSetup(userId, credential, null, entry), async () => (await Run<IMediator, RejectPlanResponse>(m => m.SendAsync<RejectPlanCommand, RejectPlanResponse>(new RejectPlanCommand { PlanId = planId }), builder => AsCaller(builder, userId))).Data);

    private Task<List<PlanApprovalDto>> ListPendingAsync(int userId, Credential credential = Credential.Session, CallerOrigin? entry = null) => AsCallerAsync(new CallerSetup(userId, credential, null, entry), async () => (await Run<IMediator, ListPendingPlanApprovalsResponse>(m => m.RequestAsync<ListPendingPlanApprovalsRequest, ListPendingPlanApprovalsResponse>(new ListPendingPlanApprovalsRequest { SpaceId = 1 }), builder => AsCaller(builder, userId))).Data.Items);

    private async Task<object> TryApproveAsync(string planId, int userId = Allowed, Credential credential = Credential.Session, CallerOrigin? entry = null) => await TryAsync(() => ApproveAsync(planId, userId, credential, entry));

    private async Task<object> TryRejectAsync(string planId, int userId = Allowed, Credential credential = Credential.Session, CallerOrigin? entry = null) => await TryAsync(() => RejectAsync(planId, userId, credential, entry));

    private async Task<object> TryListPendingAsync(int userId, Credential credential = Credential.Session, CallerOrigin? entry = null) => await TryAsync(() => ListPendingAsync(userId, credential, entry));

    private static async Task<object> TryAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private async Task<T> AsCallerAsync<T>(CallerSetup setup, Func<Task<T>> action)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(Identity(setup.Credential, setup.UserId)) };

        if (setup.IdempotencyKey != null) http.Request.Headers["Idempotency-Key"] = setup.IdempotencyKey;

        if (setup.Entry is { } entry) http.Features.Set<IAiAgentEntryFeature>(new AiAgentEntryFeature(entry));

        if (setup.RunId is { } run) http.Features.Set<IAssistantRunFeature>(new AssistantRunFeature(run));

        accessor.HttpContext = http;

        try
        {
            return await action();
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static ClaimsIdentity Identity(Credential credential, int userId) => credential == Credential.Session
        ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType)
        : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(SquidClaimTypes.ApiKeyId, "802"), new Claim(SquidClaimTypes.ApiKeyKind, "User")], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

    private static void AsCaller(ContainerBuilder builder, int userId)
    {
        builder.RegisterInstance<ICurrentUser>(new Caller(userId)).SingleInstance();
        builder.RegisterInstance<IOperationBinder>(new BodyBinder()).SingleInstance();
    }

    private sealed class Caller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"plan-approver-{id}";
        public bool IsInternal => false;
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-plan-approval-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();

        // The real policy allows only the deployment of a release, which this fixture cannot run cheaply; the same rules over the operations it can.
        builder.RegisterInstance(AssistantWritePolicy.Allowing(AssistantAllowed)).As<IAssistantWritePolicy>();
    }

    // ── World ───────────────────────────────────────────────────────────────

    private async Task SeedAsync()
    {
        await GrantAsync();
    }

    private sealed record DeployableWorld(int Environment, int Project, int NewRelease, string ProjectName, string EnvironmentName, int Production = 0, int Action = 0);

    // A project whose one step runs on the server, a lifecycle that lets release 2.0.0 into the environment, and 1.0.0 already deployed there.
    // With <paramref name="sharedWithProduction"/> its one step runs on a machine (not on the server) that sits in the environment and in a second, Production, which the test may protect;
    // with <paramref name="sensitivePrompt"/> the release asks for a sensitive value, Db.Password.
    private async Task<DeployableWorld> SeedDeployableWorldAsync(bool sharedWithProduction = false, bool sensitivePrompt = false)
    {
        DeployableWorld world = null;

        await GrantAsync();

        await Run<IRepository, IUnitOfWork, SquidDbContext, IDeploymentSnapshotService>(async (repository, unitOfWork, db, snapshots) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var lifecycle = await builder.CreateLifecycleAsync($"Lifecycle {suffix}");
            var group = await builder.CreateProjectGroupAsync($"Group {suffix}");
            var environment = await builder.CreateEnvironmentAsync($"Development {suffix}");
            var process = await builder.CreateDeploymentProcessAsync();
            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Say hello");
            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Say hello", SpecialVariables.ActionTypes.Script);

            await builder.CreateStepPropertiesAsync(step.Id, sharedWithProduction ? (SpecialVariables.Step.TargetRoles, "web") : (SpecialVariables.Step.RunOnServer, "true"));
            await builder.CreateActionPropertiesAsync(action.Id, (SpecialVariables.Action.ScriptBody, "echo hello"));

            var second = await builder.CreateDeploymentActionAsync(step.Id, 2, "Say goodbye", SpecialVariables.ActionTypes.Script);

            await builder.CreateActionPropertiesAsync(second.Id, (SpecialVariables.Action.ScriptBody, "echo goodbye"));

            var production = sharedWithProduction ? await builder.CreateEnvironmentAsync($"Production {suffix}") : null;

            if (production != null) await PlaceAlsoInAsync(db, await builder.CreateMachineAsync(environment.Id, $"web-{suffix}", "web"), production.Id);

            var project = await builder.CreateProjectAsync(0, process.Id, group.Id, lifecycle.Id, $"Web Shop {suffix}");
            var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id);
            var current = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0");
            var next = await builder.CreateReleaseAsync(project.Id, channel.Id, "2.0.0");
            var task = await builder.CreateServerTaskAsync();
            var deployment = await builder.CreateDeploymentAsync(project.Id, environment.Id, current.Id, task.Id, channel.Id);
            var phase = new LifecyclePhase { LifecycleId = lifecycle.Id, Name = $"Phase {suffix}", SortOrder = 1 };

            db.Set<LifecyclePhase>().Add(phase);
            await db.SaveChangesAsync();
            db.Set<LifecyclePhaseEnvironment>().Add(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = environment.Id, TargetType = LifecyclePhaseEnvironmentTargetType.Optional });
            db.Set<DeploymentCompletion>().Add(new DeploymentCompletion { DeploymentId = deployment.Id, State = TaskState.Success, CompletedTime = DateTimeOffset.UtcNow, SpaceId = 1 });

            var snapshot = (await snapshots.SnapshotProcessFromIdAsync(process.Id)).Id;
            current.ProjectDeploymentProcessSnapshotId = snapshot;
            next.ProjectDeploymentProcessSnapshotId = snapshot;

            if (sensitivePrompt) next.ProjectVariableSetSnapshotId = await SnapshotSensitivePromptAsync(builder, db, snapshots, project.Id);

            db.Update(current);
            db.Update(next);
            await db.SaveChangesAsync();

            world = new DeployableWorld(environment.Id, project.Id, next.Id, project.Name, environment.Name, production?.Id ?? 0, action.Id);
        });

        return world;
    }

    private static async Task PlaceAlsoInAsync(SquidDbContext db, Machine machine, int environmentId)
    {
        machine.EnvironmentIds = JsonSerializer.Serialize(JsonSerializer.Deserialize<int[]>(machine.EnvironmentIds)!.Append(environmentId));
        db.Update(machine);
        await db.SaveChangesAsync();
    }

    private static async Task<int> SnapshotSensitivePromptAsync(TestDataBuilder builder, SquidDbContext db, IDeploymentSnapshotService snapshots, int projectId)
    {
        var variableSet = await builder.CreateVariableSetAsync(VariableSetOwnerType.Project, projectId);
        var password = await builder.CreateVariableAsync(variableSet.Id, "Db.Password", string.Empty, isSensitive: true);

        password.PromptLabel = "Database password";
        password.PromptRequired = true;
        db.Update(password);
        await db.SaveChangesAsync();

        return (await snapshots.SnapshotVariableSetFromIdsAsync([variableSet.Id])).Id;
    }

    private async Task<int> InsertEnvironmentAsync()
    {
        var id = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => id = (await new TestDataBuilder(repository, unitOfWork).CreateEnvironmentAsync($"Doomed {Guid.NewGuid():N}")).Id);

        return id;
    }

    // Fails the next update of the environment once, as a transient fault would: a sequence is not rolled back with the failed statement.
    private async Task FailNextUpdateOnceAsync(int environmentId)
    {
        var name = $"plan_fail_{environmentId}_{Guid.NewGuid():N}";

        await ExecuteSqlAsync($"CREATE SEQUENCE {name}");
        await ExecuteSqlAsync($"CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN IF nextval('{name}') = 1 THEN RAISE EXCEPTION 'transient fault'; END IF; RETURN NEW; END $f$");
        await ExecuteSqlAsync($"CREATE TRIGGER {name} BEFORE UPDATE ON environment FOR EACH ROW WHEN (OLD.id = {environmentId}) EXECUTE FUNCTION {name}()");
    }

    // The database refuses to delete the environment, so a plan deleting it fails without changing what it named.
    private async Task RefuseDeletingAsync(int environmentId)
    {
        var name = $"plan_refuse_{environmentId}_{Guid.NewGuid():N}";

        await ExecuteSqlAsync($"CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$");
        await ExecuteSqlAsync($"CREATE TRIGGER {name} BEFORE DELETE ON environment FOR EACH ROW WHEN (OLD.id = {environmentId}) EXECUTE FUNCTION {name}()");
    }

    private async Task GrantAsync()
    {
        if (await ScalarAsync<long>($"SELECT count(*) FROM team_member WHERE user_id = {Allowed}") > 0) return;

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var role = new UserRole { Name = "Everything but system administration", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            var team = new Team { Name = "plan-approval-team", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = Allowed });
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = Other });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 });
        });
    }

    // ── Database ────────────────────────────────────────────────────────────

    private Task<List<string>> QueryAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();

        while (await reader.ReadAsync()) values.Add(reader.GetString(0));

        return values;
    });

    private Task<T> ScalarAsync<T>(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);

        return (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T));
    });

    private Task ExecuteSqlAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);

        return await command.ExecuteNonQueryAsync();
    });

    private Task<T> WithConnectionAsync<T>(Func<NpgsqlConnection, Task<T>> action) => Run<SquidDbContext, T>(async context =>
    {
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync();

        return await action(connection);
    });
}
