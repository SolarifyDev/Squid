using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers;
using Squid.Message.Attributes;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.IntegrationTests.Helpers;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Interruption;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.Deployments;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Plans;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Variable;
using Squid.Message.Requests.Plans;

namespace Squid.IntegrationTests.Services.Plans;

/// <summary>
/// Previews against real Postgres through the real Mediator pipe (space, authorization, unit of work, validation, idempotency, dry run), the
/// real plan service, state stamps, permission checks and canonical reads. Only the binding from operation id to message is a fixture here (the
/// API's binder needs the hosted route table; it is unit-tested and driven over HTTP in the E2E tier). The convergence check: previews of a
/// create, an update, a delete and a deployment leave every row of every table exactly as it was and record no event and no idempotency key.
/// The rich previews (a deployment's own checks, a variable set's scope references and protected environments) run on the same real services.
/// </summary>
public class PlanPreviewIntegrationTests : IntegrationTestBase<PlanPreviewIntegrationTests>
{
    private const int Allowed = 7300;
    private const int Unprivileged = 7301;
    private const int Administrator = 7302;

    private static readonly RecordingCacheManager Cache = new();
    private static readonly JsonSerializerOptions TriggerConfigurationJson = new(JsonSerializerDefaults.Web);

    public PlanPreviewIntegrationTests() : base("PlanPreview", "squid_it_plan_preview", Register)
    {
    }

    private const string Secret = "plan-preview-secret-value";

    private sealed record World(int Environment, int Doomed, int Release, int Interruption, int VariableSet, int Project, int Foreign, int Scoped, int Process, int Step, int Group, int Lifecycle, int ForeignGroup, int ForeignLifecycle, int Trigger);

    public enum Credential { Session, UserKey, AiAgentKey }

    public enum AgentAccessSetting { Enabled = 1, ReadOnly = 2, Disabled = 3 }

    [Fact]
    public async Task PreviewOfACreateUpdateDeleteAndDeployment_WritesNothing_ReservesNoKey_AndIssuesAToken()
    {
        var world = await SeedAsync();
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), idempotencyKey: "preview-key", "create", "update", "delete", "deploy");

        (await SnapshotAsync()).ShouldBe(before, "a preview must not write a single row (events and idempotency records included)");
        plan.Operations.Select(o => (o.Ref, o.Outcome)).ShouldBe([("create", PlanOperationOutcome.Ready), ("update", PlanOperationOutcome.Ready), ("delete", PlanOperationOutcome.Ready), ("deploy", PlanOperationOutcome.Ready)]);
        plan.Token.ShouldNotBeNullOrEmpty();
        plan.Risk.ShouldBe(ChangeRisk.High);
        plan.RequiresConfirmation.ShouldBeTrue();
    }

    [Fact]
    public async Task Preview_DescribesEachOperation_WithItsTargetsPermissionsAndDiff()
    {
        var world = await SeedAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), null, "create", "update", "delete", "deploy");
        var (create, update, delete, deploy) = (plan.Operations[0], plan.Operations[1], plan.Operations[2], plan.Operations[3]);

        create.Summary.ShouldBe("Create an environment in the current space.");
        create.Risk.ShouldBe(ChangeRisk.Low);
        create.Diff.ShouldBeNull();
        update.Diff.Changes.Single(c => c.Path == "/name").Requested!.Value.GetString().ShouldBe("Renamed");
        update.Diff.Changes.Select(c => c.Path).ShouldNotContain("/id");
        delete.Diff.Changes.Select(c => c.Path).ShouldContain("/name");
        deploy.Targets.Select(t => (t.Kind, t.Id, t.Found)).ShouldBe([(ResourceKind.Release, world.Release, true), (ResourceKind.Environment, world.Environment, true)]);
        plan.Operations.SelectMany(o => o.Permissions).ShouldAllBe(p => p.Granted);
        deploy.Permissions.Select(p => p.Permission).ShouldBe(["DeploymentCreate"]);
    }

    [Fact]
    public async Task Preview_AsksForMakingAProject_OnlyOfANewApp()
    {
        var plan = await PreviewAsync(Allowed, Binder(await SeedAsync()), null, "publish-new-app", "publish-new-version");
        var (newApp, newVersion) = (plan.Operations[0].Permissions.Select(p => p.Permission).ToList(), plan.Operations[1].Permissions.Select(p => p.Permission).ToList());

        newApp.ShouldBe(["FeedView", "MachineView", "ProjectCreate", "ProcessEdit", "ReleaseCreate", "ReleaseEdit", "DeploymentCreate"]);
        newVersion.ShouldBe(newApp.Where(p => p != "ProjectCreate"));
    }

    [Fact]
    public async Task Preview_ByACallerWithoutThePermission_IsBlocked_GetsNoToken_AndWritesNothing()
    {
        var world = await SeedAsync();
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(Unprivileged, Binder(world), null, "update");

        (await SnapshotAsync()).ShouldBe(before);
        var update = plan.Operations.ShouldHaveSingleItem();
        update.Outcome.ShouldBe(PlanOperationOutcome.Blocked);
        update.Blockers.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.PermissionDenied);
        update.Permissions.ShouldAllBe(p => !p.Granted);
        update.Diff.UnavailableReason.ShouldBe(PlanDiffDto.ReadDenied);
        plan.Token.ShouldBeNull();
    }

    [Fact]
    public async Task TheToken_BindsTheCallerAndTheState_AndTheStateChangesWithANamedResource()
    {
        var world = await SeedAsync();

        var first = await PreviewAsync(Allowed, Binder(world), null, "update");
        var unchanged = await PreviewAsync(Allowed, Binder(world), null, "update");
        await ExecuteSqlAsync($"UPDATE environment SET last_modified_date = last_modified_date + interval '1 second' WHERE id = {world.Environment}");
        var changed = await PreviewAsync(Allowed, Binder(world), null, "update");

        unchanged.StateFingerprint.ShouldBe(first.StateFingerprint);
        changed.StateFingerprint.ShouldNotBe(first.StateFingerprint);

        var payload = await Run<PlanTokenCodec, PlanTokenPayload>(codec => Task.FromResult(codec.Read(first.Token, DateTimeOffset.UtcNow)));
        payload.UserId.ShouldBe(Allowed);
        payload.SpaceId.ShouldBe(1);
        payload.StateFingerprint.ShouldBe(first.StateFingerprint);
        payload.Risk.ShouldBe(ChangeRisk.Medium);
        DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt).ShouldBe(first.ExpiresAt!.Value);
    }

    [Fact]
    public async Task EveryResourceKind_IsStampedByARealQuery_AndAMissingIdIsAbsent()
    {
        await SeedAsync();

        foreach (var kind in Enum.GetValues<ResourceKind>())
        {
            var stamps = await Run<IResourceStateStamps, IReadOnlyDictionary<int, string>>(s => s.StampAsync(kind, [1, int.MaxValue], CancellationToken.None));

            stamps.Keys.ShouldBe([1, int.MaxValue], ignoreOrder: true, customMessage: kind.ToString());
            stamps[int.MaxValue].ShouldBe(IResourceStateStamps.Absent, kind.ToString());
        }
    }

    [Theory]
    [InlineData(Credential.AiAgentKey, true)]
    [InlineData(Credential.UserKey, false)]
    [InlineData(Credential.Session, false)]
    public async Task PreviewOfAHumanOnlyCommand_IsBlockedForAnAiAgentOnly_AndWritesNothing(Credential credential, bool refused)
    {
        var world = await SeedAsync();
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(credential, Allowed, Binder(world), null, "submit", "protect");

        (await SnapshotAsync()).ShouldBe(before);
        plan.Operations.Select(o => o.Outcome).ShouldAllBe(outcome => outcome == (refused ? PlanOperationOutcome.Blocked : PlanOperationOutcome.Ready));
        plan.Operations.SelectMany(o => o.Blockers).Select(b => b.Code).ShouldBe(refused ? [PlanIssueCodes.HumanOnlyOperation, PlanIssueCodes.HumanOnlyOperation] : []);
        (plan.Token == null).ShouldBe(refused);
    }

    // A slot is a row and a link that invites a person to type a real secret: an AI agent previewing in a ReadOnly space, where the plan can never
    // be applied, is given neither. The same preview in an Enabled space asks, and a person is not held back by the policy.
    [Theory]
    [InlineData(Credential.AiAgentKey, AgentAccessSetting.ReadOnly, 0)]
    [InlineData(Credential.AiAgentKey, AgentAccessSetting.Enabled, 1)]
    [InlineData(Credential.UserKey, AgentAccessSetting.ReadOnly, 1)]
    public async Task ANewSecret_OpensNoSlot_WhenAnAiAgentPreviewsInASpaceThatIsNotEnabled(Credential credential, AgentAccessSetting access, int slots)
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"INSERT INTO space_agent_policy (space_id, agent_access, medium_risk_mode, created_date, created_by, last_modified_date, last_modified_by) VALUES (1, {(int)access}, 1, now(), 1, now(), 1) ON CONFLICT (space_id) DO UPDATE SET agent_access = EXCLUDED.agent_access");

        try
        {
            var before = await SnapshotAsync();
            var plan = await PreviewAsync(credential, Allowed, Binder(world), null, "secret-ask");

            (await ScalarAsync<long>("SELECT count(*) FROM secret_slot")).ShouldBe(slots);
            plan.SecretsNeeded.Count.ShouldBe(slots);
            // The dry run's own gate refuses the change too (ReadOnly), so the plan is blocked twice over: once for the secret, once for the message.
            plan.Operations.Single().Blockers.Select(b => b.Code).ShouldBe(slots == 0 ? [PlanIssueCodes.AiAgentWritesDisabled, access == AgentAccessSetting.Disabled ? PlanIssueCodes.AiAgentAccessDisabled : PlanIssueCodes.AiAgentWritesDisabled] : [PlanIssueCodes.SecretNeeded]);
            plan.Operations.Single().Blockers.Count(b => b.Code == PlanIssueCodes.AiAgentWritesDisabled && b.Field == "/body/variables/0/value").ShouldBe(slots == 0 ? 1 : 0);
            plan.Token.ShouldBeNull();

            if (slots == 0) (await SnapshotAsync()).ShouldBe(before, "a preview in a space that is not Enabled must not write a single row, a secret slot included");
        }
        finally
        {
            await ExecuteSqlAsync("DELETE FROM space_agent_policy WHERE space_id = 1; DELETE FROM secret_slot");
        }
    }

    // A Disabled space refuses the plan request itself before any operation is previewed, so no slot can be asked for there either.
    [Fact]
    public async Task APlanPreview_ByAnAiAgentInADisabledSpace_IsRefusedWholesale_AndOpensNoSlot()
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"INSERT INTO space_agent_policy (space_id, agent_access, medium_risk_mode, created_date, created_by, last_modified_date, last_modified_by) VALUES (1, {(int)AgentAccessSetting.Disabled}, 1, now(), 1, now(), 1) ON CONFLICT (space_id) DO UPDATE SET agent_access = EXCLUDED.agent_access");

        try
        {
            await Should.ThrowAsync<Squid.Core.Services.AiAgents.Exceptions.AiAgentAccessDisabledException>(() => PreviewAsync(Credential.AiAgentKey, Allowed, Binder(world), null, "secret-ask"));

            (await ScalarAsync<long>("SELECT count(*) FROM secret_slot")).ShouldBe(0L);
        }
        finally
        {
            await ExecuteSqlAsync("DELETE FROM space_agent_policy WHERE space_id = 1; DELETE FROM secret_slot");
        }
    }

    // ── Rich previews ───────────────────────────────────────────────────────

    [Fact]
    public async Task ADeploymentPreview_IsRich_WithTheStepsTargetsAndLifecycleOfTheRealPreview()
    {
        var world = await SeedAsync();

        var deploy = (await PreviewAsync(Allowed, Binder(world), null, "deploy")).Operations.Single();

        deploy.Outcome.ShouldBe(PlanOperationOutcome.Ready, string.Join("; ", deploy.Blockers.Select(b => b.Message)));
        deploy.Completeness.ShouldBe(PreviewCompleteness.Rich);
        deploy.Rich!.Value.GetProperty("canDeploy").GetBoolean().ShouldBeTrue();
        deploy.Rich.Value.GetProperty("allowedEnvironmentIds").EnumerateArray().Select(e => e.GetInt32()).ShouldContain(world.Environment);
        deploy.Rich.Value.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("stepName").GetString()).ShouldBe(["Say hello"]);
    }

    [Fact]
    public async Task ADeploymentOfAReleaseThatDoesNotExist_IsBlockedUnderAStableCode_GetsNoToken_AndWritesNothing()
    {
        var world = await SeedAsync();
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), "missing-release-key", "deploy-missing", "deploy-outside-lifecycle");

        (await SnapshotAsync()).ShouldBe(before);
        plan.Operations.ShouldAllBe(o => o.Outcome == PlanOperationOutcome.Blocked && o.Completeness == PreviewCompleteness.Rich);
        plan.Operations.Select(o => string.Join(",", o.Blockers.Select(b => b.Code))).ShouldBe([PlanIssueCodes.ReleaseNotFound, PlanIssueCodes.EnvironmentNotAllowedByLifecycle]);
        plan.Token.ShouldBeNull();
    }

    [Fact]
    public async Task ACallerThePipelineRefuses_GetsNoRichPreview()
    {
        var world = await SeedAsync();

        var deploy = (await PreviewAsync(Unprivileged, Binder(world), null, "deploy-missing")).Operations.Single();

        deploy.Blockers.Select(b => b.Code).ShouldBe([PlanIssueCodes.PermissionDenied], "a previewer reads with the service's rights, so it runs only after the pipeline let the caller through");
        deploy.Completeness.ShouldBe(PreviewCompleteness.Generic);
        deploy.Rich.ShouldBeNull();
    }

    [Fact]
    public async Task AVariableScopeOfAnotherSpace_IsBlockedAtPreview_RevealsNothingAboutIt_AndWritesNothing()
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {world.Foreign}");
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), null, "scope-foreign", "create-scope-foreign");

        (await SnapshotAsync()).ShouldBe(before);
        plan.Operations.ShouldAllBe(o => o.Outcome == PlanOperationOutcome.Blocked && o.Completeness == PreviewCompleteness.Rich);
        plan.Operations.Select(o => o.Blockers.Single().Code).ShouldBe([PlanIssueCodes.ReferencesOutsideSpace, PlanIssueCodes.ReferencesOutsideSpace]);
        plan.Operations.ShouldAllBe(o => o.Blockers.Single().Message.Contains(world.Foreign.ToString()));
        plan.Operations.SelectMany(o => o.RiskReasons).ShouldBeEmpty("an environment of another space is never looked up: whether it is protected, and its name, stay unknown");
        JsonSerializer.Serialize(plan).ShouldNotContain("Foreign ");
        plan.Token.ShouldBeNull();
    }

    // The plan's space is the project's space even when the project's body names none, so a project group or lifecycle of another space is a
    // blocker at preview, as the save refuses it. The caller is a system administrator, whom authorization lets act on resources of several
    // spaces at once, so only the same-space check stands in the way.
    [Fact]
    public async Task AProjectNamingAnotherSpacesGroupOrLifecycle_IsBlockedAtPreview_AsTheSaveRefusesIt_AndWritesNothing()
    {
        var world = await SeedAsync();
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(Administrator, Binder(world), null, "create-project-foreign", "update-project-foreign", "create-project");

        (await SnapshotAsync()).ShouldBe(before);
        plan.Operations.Select(o => (o.Ref, o.Outcome, string.Join(",", o.Blockers.Select(b => b.Code)))).ShouldBe([("create-project-foreign", PlanOperationOutcome.Blocked, PlanIssueCodes.ReferencesOutsideSpace), ("update-project-foreign", PlanOperationOutcome.Blocked, PlanIssueCodes.ReferencesOutsideSpace), ("create-project", PlanOperationOutcome.Ready, "")]);
        plan.Operations[0].Blockers.Single().Message.ShouldBe($"ProjectGroup {world.ForeignGroup} not found in space 1");
        plan.Operations[1].Blockers.Single().Message.ShouldBe($"Lifecycle {world.ForeignLifecycle} not found in space 1");
        plan.Operations.ShouldAllBe(o => o.Completeness == PreviewCompleteness.Rich);
        plan.Token.ShouldBeNull();
    }

    [Fact]
    public async Task APreviewerThatFails_BlocksOnlyItsOwnOperation_UnderAStableCode()
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"UPDATE release SET project_deployment_process_snapshot_id = 987654321 WHERE id = {world.Release}");

        var plan = await PreviewAsync(Allowed, Binder(world), null, "deploy", "update");

        var (deploy, update) = (plan.Operations[0], plan.Operations[1]);
        deploy.Outcome.ShouldBe(PlanOperationOutcome.Blocked);
        deploy.Blockers.Select(b => b.Code).ShouldBe([PlanIssueCodes.PreviewFailed]);
        deploy.Blockers.Single().Message.ShouldNotContain("987654321", Case.Insensitive, "what failed stays in the server log");
        deploy.Completeness.ShouldBe(PreviewCompleteness.Generic);
        deploy.Rich.ShouldBeNull();
        update.Outcome.ShouldBe(PlanOperationOutcome.Ready);
        plan.Token.ShouldBeNull();
    }

    [Fact]
    public async Task AVariableSetSaveReadAtAnOlderVersion_IsAConflictAtPreview()
    {
        var world = await SeedAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), null, "secret-stale", "secret");

        plan.Operations.Select(o => string.Join(",", o.Blockers.Select(b => b.Code))).ShouldBe([PlanIssueCodes.Conflict, ""]);
    }

    [Fact]
    public async Task ASensitiveValue_NeverAppearsAnywhereInThePreview()
    {
        var world = await SeedAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), null, "secret");
        var json = JsonSerializer.Serialize(plan);

        json.ShouldNotContain(Secret);
        json.ShouldNotContain("stored-secret-value");
        plan.Operations.Single().Diff.Changes.Single(c => c.Path == "/variables").Requested!.Value.GetRawText().ShouldContain("\"visible-value\"");
    }

    [Fact]
    public async Task TouchingAProtectedEnvironment_IsReportedAsARiskReason_WithoutActingOnIt()
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id IN ({world.Environment}, {world.Scoped})");
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), null, "deploy", "secret", "create-scope-protected", "update", "delete-variables");

        (await SnapshotAsync()).ShouldBe(before);
        plan.Operations.Select(o => string.Join(",", o.RiskReasons.Select(r => $"{r.Code}:{r.EnvironmentId}"))).ShouldBe([$"ProtectedEnvironment:{world.Environment}", $"ProtectedEnvironment:{world.Scoped}", $"ProtectedEnvironment:{world.Environment}", $"ProtectedEnvironment:{world.Environment}", $"ProtectedEnvironment:{world.Scoped}"]);
        plan.Operations[0].RiskReasons.Single().EnvironmentName.ShouldStartWith("Staging");
        plan.Operations[3].Completeness.ShouldBe(PreviewCompleteness.Generic, "a command without a previewer gets the reason from its resolved targets");
        plan.Operations.Select(o => o.Outcome).ShouldAllBe(outcome => outcome == PlanOperationOutcome.Ready);
        plan.Operations.Select(o => o.Risk).ShouldBe([ChangeRisk.High, ChangeRisk.Medium, ChangeRisk.Medium, ChangeRisk.Medium, ChangeRisk.High], "a preview reports the reason; the AI-agent risk gate is what raises the risk");
        plan.Token.ShouldNotBeNull();
    }

    [Fact]
    public async Task AutoDeployWithAllEnvironments_ReportsProtectedEnvironmentsInTheProjectSpace()
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id IN ({world.Environment}, {world.Scoped}, {world.Foreign})");
        var command = new CreateProjectTriggerCommand
        {
            ProjectId = world.Project,
            Name = "Auto-deploy",
            TriggerType = ProjectTriggerTypes.DeploymentTarget,
            ActionType = ProjectTriggerActions.AutoDeploy,
            Configuration = JsonSerializer.SerializeToElement(new DeploymentTargetTriggerConfiguration { SchemaVersion = 1, EnvironmentIds = [] }, TriggerConfigurationJson)
        };

        var plan = await PreviewAsync(Allowed, new FixtureBinder(new() { ["trigger"] = () => new BoundOperation(command, "POST", null, [], []) }), null, "trigger");

        var operation = plan.Operations.Single();
        operation.Blockers.ShouldBeEmpty();
        operation.RiskReasons.Select(r => r.EnvironmentId).ShouldBe([world.Environment, world.Scoped], ignoreOrder: true);
        operation.RiskReasons.ShouldAllBe(r => r.Code == PlanRiskReasonDto.ProtectedEnvironment);
    }

    [Fact]
    public async Task AnUnprotectedEnvironment_IsNoRiskReason()
    {
        var world = await SeedAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), null, "deploy", "secret");

        plan.Operations.SelectMany(o => o.RiskReasons).ShouldBeEmpty();
    }

    // ── The version the caller named ────────────────────────────────────────

    [Fact]
    public async Task ADeploymentOfAReleaseOfAnotherVersion_IsBlocked_NamingTheReleaseOfTheVersionAsked_InEveryChannel()
    {
        var world = await SeedAsync();
        var (inDefault, inBeta) = await AddReleasesAsync(world, "1.1.0");

        var plan = await PreviewAsync(Allowed, Binder(world), null, "deploy-version-other");

        var blocker = plan.Operations.Single().Blockers.Single();
        blocker.Code.ShouldBe(PlanIssueCodes.ReleaseVersionMismatch);
        blocker.Field.ShouldBe("ReleaseId");
        blocker.Message.ShouldStartWith($"Release {world.Release} of project \"Project ");
        blocker.Message.ShouldContain($"is version 1.0.0, not 1.1.0; version 1.1.0 is release {inDefault} (channel \"Default\"), release {inBeta} (channel \"Beta\").");
        plan.Operations.Single().Outcome.ShouldBe(PlanOperationOutcome.Blocked);
        plan.Token.ShouldBeNull();
    }

    [Fact]
    public async Task ADeploymentOfAReleaseWhenTheProjectHasNoSuchVersion_SaysSo_AndNamesNothingOfAnotherProject()
    {
        var world = await SeedAsync();
        await AddReleaseOfAnotherProjectAsync(world, "7.7.7");

        var message = (await PreviewAsync(Allowed, Binder(world), null, "deploy-version-unknown")).Operations.Single().Blockers.Single().Message;

        message.ShouldEndWith("is version 1.0.0, not 7.7.7; the project has no release of version 7.7.7.");
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData("deploy-version-matching")]
    [InlineData("deploy-version-padded")]
    [InlineData("deploy-version-blank")]
    public async Task ADeploymentThatNamesTheRightVersion_OrNone_IsReady(string operation)
    {
        var world = await SeedAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), null, operation);

        plan.Operations.Single().Outcome.ShouldBe(PlanOperationOutcome.Ready, string.Join("; ", plan.Operations.Single().Blockers.Select(b => b.Message)));
        plan.Operations.Single().Details.ShouldContain(d => d.StartsWith("Deploy release 1.0.0 of project"));
    }

    [Fact]
    public async Task TheVersionIsComparedIgnoringCase()
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"UPDATE release SET version = '1.0.0-RC' WHERE id = {world.Release}");

        await CreateDeploymentAsync(world, "1.0.0-rc");
    }

    [Fact]
    public async Task ACallerWithoutThePermission_IsToldNothingOfTheVersions()
    {
        var world = await SeedAsync();
        await AddReleasesAsync(world, "1.1.0");

        var deploy = (await PreviewAsync(Unprivileged, Binder(world), null, "deploy-version-other")).Operations.Single();

        deploy.Blockers.Select(b => b.Code).ShouldBe([PlanIssueCodes.PermissionDenied]);
        JsonSerializer.Serialize(deploy).ShouldNotContain("1.1.0");
    }

    [Fact]
    public async Task TheCreate_RefusesAReleaseOfAnotherVersion_WritesNothing_AndAcceptsAMatchOrNone()
    {
        var world = await SeedAsync();
        var (inDefault, _) = await AddReleasesAsync(world, "1.1.0");

        var refused = await Should.ThrowAsync<Squid.Core.Services.Deployments.Deployments.Exceptions.ReleaseVersionMismatchException>(() => CreateDeploymentAsync(world, "1.1.0"));

        refused.Message.ShouldContain($"is version 1.0.0, not 1.1.0; version 1.1.0 is release {inDefault}");
        (await ScalarAsync<long>("SELECT count(*) FROM deployment")).ShouldBe(1L, "only the seeded deployment");

        await CreateDeploymentAsync(world, " 1.0.0 ");
        await CreateDeploymentAsync(world, null);

        (await ScalarAsync<long>("SELECT count(*) FROM deployment")).ShouldBe(3L);
    }

    [Fact]
    public async Task AReleaseWhoseVersionChangedAfterThePreview_IsRefusedByTheCreate()
    {
        var world = await SeedAsync();

        (await PreviewAsync(Allowed, Binder(world), null, "deploy-version-matching")).Operations.Single().Outcome.ShouldBe(PlanOperationOutcome.Ready);
        await ExecuteSqlAsync($"UPDATE release SET version = '9.9.9' WHERE id = {world.Release}");

        var refused = await Should.ThrowAsync<Squid.Core.Services.Deployments.Deployments.Exceptions.ReleaseVersionMismatchException>(() => CreateDeploymentAsync(world, "1.0.0"));

        refused.Message.ShouldContain("is version 9.9.9, not 1.0.0; the project has no release of version 1.0.0.");
    }

    [Fact]
    public async Task TheCreateOfAReleaseTheCallerMayNotDeploy_IsRefusedByAuthorization_BeforeAnyVersionIsRead()
    {
        var world = await SeedAsync();
        await AddReleasesAsync(world, "1.1.0");

        var refused = await Should.ThrowAsync<Exception>(() => CreateDeploymentAsync(world, "1.1.0", Unprivileged));

        refused.ShouldBeOfType<Squid.Core.Services.Authorization.Exceptions.PermissionDeniedException>();
        refused.Message.ShouldNotContain("1.1.0");
    }

    private Task CreateDeploymentAsync(World world, string releaseVersion, int userId = Allowed)
    {
        var command = new CreateDeploymentCommand { SpaceId = 1, ReleaseId = world.Release, EnvironmentId = world.Environment, ReleaseVersion = releaseVersion };

        return Run<IMediator, CreateDeploymentResponse>(m => m.SendAsync<CreateDeploymentCommand, CreateDeploymentResponse>(command), builder => AsCaller(builder, userId, Binder(world)));
    }

    // Release 1.0.0 is the seeded one in the project's default channel: the same version is added to it as a later release and to a second channel.
    private async Task<(int InDefault, int InBeta)> AddReleasesAsync(World world, string version)
    {
        var ids = (0, 0);

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == world.Project);
            var beta = await builder.CreateChannelAsync(world.Project, world.Lifecycle, "Beta");

            ids = ((await builder.CreateReleaseAsync(world.Project, channel.Id, version)).Id, (await builder.CreateReleaseAsync(world.Project, beta.Id, version)).Id);
        });

        return ids;
    }

    private Task AddReleaseOfAnotherProjectAsync(World world, string version) => Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
    {
        var builder = new TestDataBuilder(repository, unitOfWork);
        var other = await builder.CreateProjectAsync(0, world.Process, world.Group, world.Lifecycle, $"Other {Guid.NewGuid():N}");
        var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == other.Id);

        await builder.CreateReleaseAsync(other.Id, channel.Id, version);
    });

    // ── Guard: every environment reference of a previewed command ───────────

    public static IEnumerable<object[]> PreviewedCommands() => typeof(IOperationPreviewer).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IOperationPreviewer).IsAssignableFrom(t)).Select(t => new object[] { ((IOperationPreviewer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t)).MessageType });

    /// <summary>
    /// Every environment reference a previewed command can carry, wherever it sits (a <c>[ResourceScope(Environment)]</c> or <c>*EnvironmentId*</c>
    /// property, or a variable scope), filled with a protected environment one at a time and previewed through the real plan service: each
    /// must come back as a risk reason. A new previewer needs a base command here; a new reference no path reads fails.
    /// </summary>
    [Theory]
    [MemberData(nameof(PreviewedCommands))]
    public async Task EveryEnvironmentReference_OfAPreviewedCommand_IsReportedWhenProtected(Type commandType)
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {world.Doomed}");

        BaseCommands.ShouldContainKey(commandType, $"add a base command for the new previewer of {commandType.Name}");

        foreach (var (slot, seed) in EnvironmentSlots(commandType, string.Empty))
        {
            var command = BaseCommands[commandType](world);
            seed(command, world.Doomed);

            var plan = await PreviewAsync(Allowed, new FixtureBinder(new() { ["guard"] = () => new BoundOperation(command, MethodOf(commandType), null, [], []) }), null, "guard");

            plan.Operations.Single().RiskReasons.Select(r => r.EnvironmentId).ShouldContain(world.Doomed, $"{commandType.Name}{slot} names a protected environment the preview did not report");
        }
    }

    // A step replacement also touches the environments its stored actions are scoped to: it removes that scoping.
    [Fact]
    public async Task AStepReplacement_ReportsTheProtectedEnvironmentItsStoredActionIsScopedTo()
    {
        var world = await SeedAsync();
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {world.Doomed}");
        await ExecuteSqlAsync($"INSERT INTO action_environments (action_id, environment_id) SELECT id, {world.Doomed} FROM deployment_action WHERE step_id = {world.Step}");

        var command = BaseCommands[typeof(UpdateDeploymentStepCommand)](world);
        var plan = await PreviewAsync(Allowed, new FixtureBinder(new() { ["step"] = () => new BoundOperation(command, "PUT", null, [], []) }), null, "step");

        plan.Operations.Single().RiskReasons.Select(r => r.EnvironmentId).ShouldContain(world.Doomed);
    }

    private static readonly Dictionary<Type, Func<World, object>> BaseCommands = new()
    {
        [typeof(CreateDeploymentCommand)] = world => new CreateDeploymentCommand { ReleaseId = world.Release, EnvironmentId = world.Environment },
        [typeof(CreateVariableSetCommand)] = world => new CreateVariableSetCommand { Name = "guard", OwnerId = world.Project, OwnerType = VariableSetOwnerType.Project },
        [typeof(UpdateVariableSetCommand)] = world => new UpdateVariableSetCommand { Id = world.VariableSet, Name = "guard", OwnerId = world.Project, OwnerType = VariableSetOwnerType.Project },
        [typeof(DeleteVariableSetCommand)] = world => new DeleteVariableSetCommand { Id = world.VariableSet },
        [typeof(UpdateDeploymentStepCommand)] = world => new UpdateDeploymentStepCommand { Id = world.Step, ProcessId = world.Process, Step = new CreateOrUpdateDeploymentStepModel { Name = "guard", Actions = [new CreateOrUpdateDeploymentActionModel { Name = "guard", ActionType = SpecialVariables.ActionTypes.Script, Properties = [new ActionPropertyModel { PropertyName = SpecialVariables.Action.ScriptBody, PropertyValue = "echo" }] }] } },
        [typeof(Squid.Message.Commands.Deployments.Release.CreateReleaseCommand)] = world => new Squid.Message.Commands.Deployments.Release.CreateReleaseCommand { ProjectId = world.Project, Version = "9.9.9-guard" },
        [typeof(Squid.Message.Commands.Publishing.PublishPackageCommand)] = world => new Squid.Message.Commands.Publishing.PublishPackageCommand { PackageId = "guard", Version = "1.0.0", EnvironmentId = world.Environment, TargetRoles = ["web"], Inputs = new() { ["hostPort"] = "8080" } },
        [typeof(Squid.Message.Commands.Deployments.ExternalFeed.UpdateExternalFeedCommand)] = _ => new Squid.Message.Commands.Deployments.ExternalFeed.UpdateExternalFeedCommand { Id = 1, FeedType = "BuiltIn", Name = "guard" },
        [typeof(CreateProjectCommand)] = world => new CreateProjectCommand { Project = ProjectBody(world.Group, world.Lifecycle) },
        [typeof(UpdateProjectCommand)] = world => new UpdateProjectCommand { Id = world.Project, Project = ProjectBody(world.Group, world.Lifecycle) },
        [typeof(CreateProjectTriggerCommand)] = world => new CreateProjectTriggerCommand
        {
            ProjectId = world.Project,
            Name = "guard",
            TriggerType = ProjectTriggerTypes.Scheduled,
            ActionType = ProjectTriggerActions.DeployLatestRelease,
            Configuration = JsonSerializer.SerializeToElement(new ScheduledDeploymentTriggerConfiguration
            {
                SchemaVersion = 1,
                SourceEnvironmentId = world.Environment,
                DestinationEnvironmentId = world.Scoped,
                TimeZoneId = "UTC",
                Schedule = new CronDeploymentSchedule { Expression = "0 0 0 * * *" }
            }, TriggerConfigurationJson)
        },
        [typeof(Squid.Message.Commands.Deployments.Channel.CreateChannelCommand)] = world => new Squid.Message.Commands.Deployments.Channel.CreateChannelCommand { Channel = new() { Name = "guard", ProjectId = world.Project, LifecycleId = world.Lifecycle } },
        [typeof(Squid.Message.Commands.Deployments.Channel.UpdateChannelCommand)] = world => new Squid.Message.Commands.Deployments.Channel.UpdateChannelCommand { Channel = new() { Name = "guard", ProjectId = world.Project, LifecycleId = world.Lifecycle } },
        [typeof(Squid.Message.Commands.ProjectTriggers.UpdateProjectTriggerCommand)] = world => new Squid.Message.Commands.ProjectTriggers.UpdateProjectTriggerCommand
        {
            ProjectId = world.Project,
            TriggerId = world.Trigger,
            ExpectedRevision = 1,
            Name = "guard-trigger",
            TriggerType = Squid.Message.Models.ProjectTriggers.ProjectTriggerTypes.DeploymentTarget,
            ActionType = Squid.Message.Models.ProjectTriggers.ProjectTriggerActions.AutoDeploy,
            Configuration = System.Text.Json.JsonSerializer.SerializeToElement(new { schemaVersion = 1, environmentIds = new[] { world.Environment } })
        },
        [typeof(Squid.Message.Commands.ProjectTriggers.EnableProjectTriggerCommand)] = world => new Squid.Message.Commands.ProjectTriggers.EnableProjectTriggerCommand { ProjectId = world.Project, TriggerId = world.Trigger, ExpectedRevision = 1 },
        [typeof(Squid.Message.Commands.ProjectTriggers.DisableProjectTriggerCommand)] = world => new Squid.Message.Commands.ProjectTriggers.DisableProjectTriggerCommand { ProjectId = world.Project, TriggerId = world.Trigger, ExpectedRevision = 1 },
        [typeof(Squid.Message.Commands.ProjectTriggers.DeleteProjectTriggerCommand)] = world => new Squid.Message.Commands.ProjectTriggers.DeleteProjectTriggerCommand { ProjectId = world.Project, TriggerId = world.Trigger, ExpectedRevision = 1 }
    };

    [Fact]
    public async Task AProjectTrigger_ReportsProtectedEnvironmentsInItsConfiguration()
    {
        var world = await SeedAsync();
        await Run<SquidDbContext>(async db =>
        {
            if (!await db.Set<UserAccount>().AnyAsync(u => u.Id == Allowed))
            {
                db.Set<UserAccount>().Add(new UserAccount
                {
                    Id = Allowed,
                    UserName = $"plan-caller-{Allowed}",
                    NormalizedUserName = $"PLAN-CALLER-{Allowed}",
                    DisplayName = "Plan Caller",
                    PasswordHash = "x"
                });
                await db.SaveChangesAsync();
            }
        });
        await ExecuteSqlAsync($"UPDATE environment SET is_protected = true WHERE id = {world.Doomed}");

        var scheduled = new Squid.Message.Commands.ProjectTriggers.CreateProjectTriggerCommand
        {
            ProjectId = world.Project,
            Name = "scheduled-protected",
            TriggerType = Squid.Message.Models.ProjectTriggers.ProjectTriggerTypes.Scheduled,
            ActionType = Squid.Message.Models.ProjectTriggers.ProjectTriggerActions.DeployLatestRelease,
            Configuration = System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                sourceEnvironmentId = world.Environment,
                destinationEnvironmentId = world.Doomed,
                timeZoneId = "UTC",
                schedule = new { type = "CronExpression", expression = "0 0 12 * * *" }
            })
        };

        var autoDeployAll = new Squid.Message.Commands.ProjectTriggers.CreateProjectTriggerCommand
        {
            ProjectId = world.Project,
            Name = "autodeploy-all",
            TriggerType = Squid.Message.Models.ProjectTriggers.ProjectTriggerTypes.DeploymentTarget,
            ActionType = Squid.Message.Models.ProjectTriggers.ProjectTriggerActions.AutoDeploy,
            Configuration = System.Text.Json.JsonSerializer.SerializeToElement(new { schemaVersion = 1 })
        };

        var binder = new FixtureBinder(new()
        {
            ["sched"] = () => new BoundOperation(scheduled, "POST", null, [], []),
            ["auto"] = () => new BoundOperation(autoDeployAll, "POST", null, [], [])
        });

        var plan = await PreviewAsync(Allowed, binder, null, "sched", "auto");

        plan.Operations[0].Outcome.ShouldBe(PlanOperationOutcome.Ready);
        plan.Operations[0].RiskReasons.Select(r => r.EnvironmentId).ShouldContain(world.Doomed);
        plan.Operations[1].Outcome.ShouldBe(PlanOperationOutcome.Ready);
        plan.Operations[1].RiskReasons.Select(r => r.EnvironmentId).ShouldContain(world.Doomed);

        // An environment-restricted caller creating an unscoped auto-deploy trigger must not see unauthorized protected environments.
        var restrictedUserId = 0;
        await Run<SquidDbContext>(async db =>
        {
            var user = new UserAccount { UserName = $"restricted-{Guid.NewGuid():N}", NormalizedUserName = $"RESTRICTED-{Guid.NewGuid():N}", DisplayName = "Restricted", PasswordHash = "x" };
            var role = new UserRole { Name = $"RestrictedTriggerRole-{Guid.NewGuid():N}" };
            var team = new Team { Name = $"RestrictedTriggerTeam-{Guid.NewGuid():N}", SpaceId = 1 };
            db.AddRange(user, role, team);
            await db.SaveChangesAsync();

            foreach (var permission in new[] { Permission.ProjectView, Permission.ProjectEdit, Permission.EnvironmentView, Permission.DeploymentView, Permission.DeploymentCreate })
                db.Add(new UserRolePermission { UserRoleId = role.Id, Permission = permission.ToString() });

            var scopedRole = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 };
            db.AddRange(new TeamMember { TeamId = team.Id, UserId = user.Id }, scopedRole);
            await db.SaveChangesAsync();

            db.Add(new ScopedUserRoleEnvironment { ScopedUserRoleId = scopedRole.Id, EnvironmentId = world.Environment });
            await db.SaveChangesAsync();
            restrictedUserId = user.Id;
        });

        var restrictedPlan = await PreviewAsync(restrictedUserId, new FixtureBinder(new()
        {
            ["auto"] = () => new BoundOperation(autoDeployAll, "POST", null, [], [])
        }), null, "auto");

        restrictedPlan.Operations[0].Outcome.ShouldBe(PlanOperationOutcome.Ready);
        restrictedPlan.Operations[0].RiskReasons.Select(r => r.EnvironmentId).ShouldNotContain(world.Doomed);

        // Disable/Delete on a stored DeployLatestReleaseToEnvironment trigger whose destination is no longer first-phase still reports the protected environment.
        var storedTriggerId = 0;
        await Run<SquidDbContext>(async db =>
        {
            var channel = await db.Set<Channel>().FirstAsync(c => c.ProjectId == world.Project);
            var trigger = new ProjectTrigger
            {
                SpaceId = 1,
                ProjectId = world.Project,
                Name = "moved-phase",
                TriggerType = Squid.Message.Models.ProjectTriggers.ProjectTriggerTypes.Scheduled,
                ActionType = Squid.Message.Models.ProjectTriggers.ProjectTriggerActions.DeployLatestReleaseToEnvironment,
                ConfigurationJson = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    channelId = channel.Id,
                    destinationEnvironmentId = world.Doomed,
                    timeZoneId = "UTC",
                    schedule = new { type = "CronExpression", expression = "0 0 12 * * *" }
                }),
                Revision = 1,
                ExecutionRevision = 1,
                ExecutionUserId = Allowed
            };
            db.Add(trigger);
            await db.SaveChangesAsync();
            storedTriggerId = trigger.Id;
        });

        var disableMoved = new Squid.Message.Commands.ProjectTriggers.DisableProjectTriggerCommand { ProjectId = world.Project, TriggerId = storedTriggerId, ExpectedRevision = 1 };
        var deleteMoved = new Squid.Message.Commands.ProjectTriggers.DeleteProjectTriggerCommand { ProjectId = world.Project, TriggerId = storedTriggerId, ExpectedRevision = 1 };

        var movedPlan = await PreviewAsync(Allowed, new FixtureBinder(new()
        {
            ["dis"] = () => new BoundOperation(disableMoved, "POST", null, [], []),
            ["del"] = () => new BoundOperation(deleteMoved, "DELETE", null, [], [])
        }), null, "dis", "del");

        movedPlan.Operations[0].Outcome.ShouldBe(PlanOperationOutcome.Ready);
        movedPlan.Operations[0].RiskReasons.Select(r => r.EnvironmentId).ShouldContain(world.Doomed);
        movedPlan.Operations[1].Outcome.ShouldBe(PlanOperationOutcome.Ready);
        movedPlan.Operations[1].RiskReasons.Select(r => r.EnvironmentId).ShouldContain(world.Doomed);
    }

    private static string MethodOf(Type commandType) => commandType.Name.StartsWith("Create") ? "POST" : commandType.Name.StartsWith("Delete") ? "DELETE" : "PUT";

    private static IEnumerable<(string Slot, Action<object, int> Seed)> EnvironmentSlots(Type type, string path)
    {
        // Trigger environments live inside JSON, so reflection needs the configuration's model.
        if (type == typeof(CreateProjectTriggerCommand))
        {
            foreach (var (slot, seed) in EnvironmentSlots(typeof(ScheduledDeploymentTriggerConfiguration), $"{path}/Configuration"))
            {
                yield return (slot, (target, id) =>
                {
                    var command = (CreateProjectTriggerCommand)target;
                    var configuration = command.Configuration.Deserialize<ScheduledDeploymentTriggerConfiguration>(TriggerConfigurationJson);
                    seed(configuration, id);
                    command.Configuration = JsonSerializer.SerializeToElement(configuration, TriggerConfigurationJson);
                });
            }
        }
        else if (type == typeof(UpdateProjectTriggerCommand))
        {
            yield return ($"{path}/Configuration/EnvironmentIds", (target, id) =>
            {
                var command = (UpdateProjectTriggerCommand)target;
                command.Configuration = JsonSerializer.SerializeToElement(new { schemaVersion = 1, environmentIds = new[] { id } });
            });
        }

        foreach (var property in MessageScopeDeclarations.ScannableProperties(type))
        {
            var at = $"{path}/{property.Name}";
            var model = MessageScopeDeclarations.ElementTypeOf(property.PropertyType) ?? property.PropertyType;

            if (NamesAnEnvironment(property)) yield return (at, (target, id) => SetId(property, target, id));

            if (MessageScopeDeclarations.ScannableProperties(model).Any(p => p.PropertyType == typeof(VariableScopeType))) yield return ($"{at}[Environment]", (target, id) => property.SetValue(target, Holding(property, EnvironmentScope(model, id))));
            else if (MessageScopeDeclarations.IsMessageModel(model) && model != type)
                foreach (var (slot, seed) in EnvironmentSlots(model, at)) yield return (slot, (target, id) => property.SetValue(target, Holding(property, Seeded(model, seed, id, Existing(property, target)))));
        }
    }

    // A list of environment ids (a step action's Environments and ExcludedEnvironments) is a reference too.
    private static bool NamesAnEnvironment(PropertyInfo property) => property.GetCustomAttributes<ResourceScopeAttribute>().Any(a => a.Kind == ResourceKind.Environment) || property.Name.Contains("EnvironmentId", StringComparison.Ordinal) || (property.PropertyType == typeof(List<int>) && property.Name.EndsWith("Environments", StringComparison.Ordinal));

    private static void SetId(PropertyInfo property, object target, int id)
    {
        if (!property.CanWrite && property.Name == "OwnerEnvironmentId")
        {
            target.GetType().GetProperty("OwnerType")!.SetValue(target, VariableSetOwnerType.Environment);
            target.GetType().GetProperty("OwnerId")!.SetValue(target, id);
            return;
        }

        property.SetValue(target, property.PropertyType == typeof(int) || property.PropertyType == typeof(int?) ? id : new List<int> { id });
    }

    // Seeds the base command's own model (or the first element of its list) when it has one, so the rest of it stays valid.
    private static object Seeded(Type model, Action<object, int> seed, int id, object existing)
    {
        var instance = existing ?? Activator.CreateInstance(model)!;
        seed(instance, id);

        return instance;
    }

    private static object EnvironmentScope(Type model, int id)
    {
        var scope = Activator.CreateInstance(model)!;

        model.GetProperties().Single(p => p.PropertyType == typeof(VariableScopeType)).SetValue(scope, VariableScopeType.Environment);
        model.GetProperties().Single(p => p.PropertyType == typeof(string) && p.Name.EndsWith("Value")).SetValue(scope, id.ToString());

        return scope;
    }

    private static object Existing(PropertyInfo property, object target) => property.GetValue(target) switch
    {
        System.Collections.IList { Count: > 0 } list => list[0],
        System.Collections.IList => null,
        var value => value
    };

    private static object Holding(PropertyInfo property, object element)
    {
        if (MessageScopeDeclarations.ElementTypeOf(property.PropertyType) == null) return element;

        var list = (System.Collections.IList)Activator.CreateInstance(property.PropertyType)!;
        list.Add(element);

        return list;
    }

    // ── Fixture binder ──────────────────────────────────────────────────────

    private static FixtureBinder Binder(World world) => new(new Dictionary<string, Func<BoundOperation>>
    {
        ["create"] = () => new BoundOperation(new CreateEnvironmentCommand { Name = $"New {Guid.NewGuid():N}", Slug = $"new-{Guid.NewGuid():N}" }, "POST", typeof(CreateEnvironmentResponse), [], []),
        ["update"] = () => new BoundOperation(new UpdateEnvironmentCommand { Id = world.Environment, Name = "Renamed", Slug = "staging" }, "PUT", typeof(UpdateEnvironmentResponse), ["Id"], [], Read(world.Environment)),
        ["delete"] = () => new BoundOperation(new DeleteEnvironmentsCommand { Ids = [world.Doomed] }, "DELETE", typeof(DeleteEnvironmentsResponse), ["Ids"], [], Read(world.Doomed)),
        ["deploy"] = () => new BoundOperation(new CreateDeploymentCommand { ReleaseId = world.Release, EnvironmentId = world.Environment }, "POST", typeof(CreateDeploymentResponse), [], []),
        ["publish-new-app"] = () => new BoundOperation(new PublishAppCommand { PackageId = "shop", Version = "1.0.0" }, "POST", typeof(PublishAppResponse), [], []),
        ["publish-new-version"] = () => new BoundOperation(new PublishAppCommand { ProjectId = world.Project, PackageId = "shop", Version = "1.0.0" }, "POST", typeof(PublishAppResponse), [], []),
        ["deploy-version-matching"] = () => Deploy(world, "1.0.0"),
        ["deploy-version-padded"] = () => Deploy(world, "  1.0.0 "),
        ["deploy-version-blank"] = () => Deploy(world, "  "),
        ["deploy-version-other"] = () => Deploy(world, "1.1.0"),
        ["deploy-version-unknown"] = () => Deploy(world, "7.7.7"),
        ["submit"] = () => new BoundOperation(new SubmitInterruptionCommand { InterruptionId = world.Interruption, Values = new() { ["Result"] = "Proceed" } }, "POST", typeof(SubmitInterruptionResponse), ["InterruptionId"], []),
        ["protect"] = () => new BoundOperation(new UpdateEnvironmentProtectionCommand { Id = world.Environment, IsProtected = false }, "PUT", typeof(UpdateEnvironmentProtectionResponse), ["Id"], []),
        ["deploy-missing"] = () => new BoundOperation(new CreateDeploymentCommand { ReleaseId = 987_654_321, EnvironmentId = world.Environment }, "POST", typeof(CreateDeploymentResponse), [], []),
        ["deploy-outside-lifecycle"] = () => new BoundOperation(new CreateDeploymentCommand { ReleaseId = world.Release, EnvironmentId = world.Doomed }, "POST", typeof(CreateDeploymentResponse), [], []),
        ["scope-foreign"] = () => SaveVariables(world, Variable("Region", "eu", world.Foreign)),
        ["create-scope-foreign"] = () => CreateVariables(world, Variable("Region", "eu", world.Foreign)),
        ["create-scope-protected"] = () => CreateVariables(world, Variable("Region", "eu", world.Environment)),
        ["secret"] = () => SaveVariables(world, new VariableModel { Name = "Password", Value = Secret, IsSensitive = true }, Variable("Region", "visible-value", 0)),
        ["secret-ask"] = () => SaveVariables(world, new VariableModel { Name = "Password", Value = Secret, IsSensitive = true }),
        ["secret-stale"] = () => SaveVariables(world, 0, new VariableModel { Name = "Password", Value = Secret, IsSensitive = true }),
        ["delete-variables"] = () => new BoundOperation(new DeleteVariableSetCommand { Id = world.VariableSet }, "DELETE", typeof(DeleteVariableSetResponse), ["Id"], []),
        ["create-project"] = () => CreateProject(world.Group, world.Lifecycle),
        ["create-project-foreign"] = () => CreateProject(world.ForeignGroup, world.Lifecycle),
        ["update-project-foreign"] = () => new BoundOperation(new UpdateProjectCommand { Id = world.Project, Project = ProjectBody(world.Group, world.ForeignLifecycle) }, "PUT", typeof(UpdateProjectResponse), ["Id"], [])
    });

    private static BoundOperation Deploy(World world, string releaseVersion) => new(new CreateDeploymentCommand { ReleaseId = world.Release, EnvironmentId = world.Environment, ReleaseVersion = releaseVersion }, "POST", typeof(CreateDeploymentResponse), [], []);

    // A project's body as an AI agent sends it: no space of its own, the plan's is meant.
    private static BoundOperation CreateProject(int groupId, int lifecycleId) => new(new CreateProjectCommand { Project = ProjectBody(groupId, lifecycleId) }, "POST", typeof(CreateProjectResponse), [], []);

    private static CreateOrUpdateProjectModel ProjectBody(int groupId, int lifecycleId) => new() { Name = $"Project {Guid.NewGuid():N}", Slug = $"project-{Guid.NewGuid():N}", Json = "{}", ProjectGroupId = groupId, LifecycleId = lifecycleId };

    private static BoundOperation SaveVariables(World world, params VariableModel[] variables) => SaveVariables(world, null, variables);

    private static BoundOperation SaveVariables(World world, int? version, params VariableModel[] variables) => new(new UpdateVariableSetCommand { Id = world.VariableSet, Name = "vars", OwnerId = world.Project, OwnerType = VariableSetOwnerType.Project, Variables = variables.ToList(), Version = version }, "PUT", typeof(UpdateVariableSetResponse), ["Id"], [], new BoundOperation(new GetVariableSetDetailRequest { Id = world.VariableSet }, "GET", typeof(GetVariableSetDetailResponse), ["Id"], []));

    private static BoundOperation CreateVariables(World world, params VariableModel[] variables) => new(new CreateVariableSetCommand { Name = "new vars", OwnerId = world.Project, OwnerType = VariableSetOwnerType.Project, Variables = variables.ToList() }, "POST", typeof(CreateVariableSetResponse), [], []);

    private static VariableModel Variable(string name, string value, int environmentId) => new() { Name = name, Value = value, Scopes = environmentId > 0 ? [new VariableScopeModel { ScopeType = VariableScopeType.Environment, ScopeValue = environmentId.ToString() }] : [] };

    private static BoundOperation Read(int environmentId) => new(new GetEnvironmentRequest { Id = environmentId }, "GET", typeof(GetEnvironmentResponse), ["Id"], []);

    private sealed class FixtureBinder(Dictionary<string, Func<BoundOperation>> operations) : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation) => operations[operation.OperationId]();
    }

    // ── Drivers ─────────────────────────────────────────────────────────────

    private Task<PlanDto> PreviewAsync(int userId, FixtureBinder binder, string idempotencyKey, params string[] operations) => PreviewAsync(Credential.Session, userId, binder, idempotencyKey, operations);

    private async Task<PlanDto> PreviewAsync(Credential credential, int userId, FixtureBinder binder, string idempotencyKey, params string[] operations)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(Identity(credential, userId)) };

        if (idempotencyKey != null) http.Request.Headers["Idempotency-Key"] = idempotencyKey;

        accessor.HttpContext = http;

        try
        {
            var request = new CreatePlanRequest { SpaceId = 1, Operations = operations.Select(o => new PlanOperationDto { Ref = o, OperationId = o, Body = o == "secret-ask" ? AskedPassword : null }).ToList() };
            var response = await Run<IMediator, CreatePlanResponse>(m => m.RequestAsync<CreatePlanRequest, CreatePlanResponse>(request), builder => AsCaller(builder, userId, binder));

            return response.Data;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static readonly JsonElement AskedPassword = JsonDocument.Parse("""{"variables":[{"name":"Password","value":{"$secret":"new","label":"Password"},"isSensitive":true}]}""").RootElement.Clone();

    private static ClaimsIdentity Identity(Credential credential, int userId) => credential == Credential.Session
        ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType)
        : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(SquidClaimTypes.ApiKeyId, "801"), new Claim(SquidClaimTypes.ApiKeyKind, (credential == Credential.AiAgentKey ? ApiKeyKind.AiAgent : ApiKeyKind.User).ToString())], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

    private static void AsCaller(ContainerBuilder builder, int userId, FixtureBinder binder)
    {
        builder.RegisterInstance<ICurrentUser>(new Caller(userId)).SingleInstance();
        builder.RegisterInstance<IOperationBinder>(binder).SingleInstance();
    }

    private sealed class Caller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"plan-caller-{id}";
        public bool IsInternal => false;
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-plan-preview-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }

    // ── World ───────────────────────────────────────────────────────────────

    private async Task<World> SeedAsync()
    {
        World world = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext, IDeploymentSnapshotService>(async (repository, unitOfWork, db, snapshots) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var lifecycle = await builder.CreateLifecycleAsync($"Lifecycle {suffix}");
            var group = await builder.CreateProjectGroupAsync($"Group {suffix}");
            var environment = await builder.CreateEnvironmentAsync($"Staging {suffix}");
            var doomed = await builder.CreateEnvironmentAsync($"Doomed {suffix}");
            var foreign = await builder.CreateEnvironmentAsync($"Foreign {suffix}");
            var scoped = await builder.CreateEnvironmentAsync($"Scoped {suffix}");
            var foreignGroup = await builder.CreateProjectGroupAsync($"Foreign group {suffix}");
            var foreignLifecycle = await builder.CreateLifecycleAsync($"Foreign lifecycle {suffix}");
            var (process, step) = await DeployableProcessAsync(builder);
            var project = await builder.CreateProjectAsync(0, process.Id, group.Id, lifecycle.Id, $"Project {suffix}");
            var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0");
            var task = await builder.CreateServerTaskAsync();
            var deployment = await builder.CreateDeploymentAsync(project.Id, environment.Id, release.Id, task.Id, channel.Id);
            var interruption = new DeploymentInterruption { ServerTaskId = task.Id, DeploymentId = deployment.Id, InterruptionType = InterruptionType.ManualIntervention, StepName = "Approve", ActionName = "Approve", SpaceId = 1 };
            var variableSet = await builder.CreateVariableSetAsync(VariableSetOwnerType.Project, project.Id);
            var stored = await builder.CreateVariableAsync(variableSet.Id, "Password", "stored-secret-value", isSensitive: true);

            var phase = new LifecyclePhase { LifecycleId = lifecycle.Id, Name = $"Phase {suffix}", SortOrder = 1 };

            db.Set<LifecyclePhase>().Add(phase);
            await db.SaveChangesAsync();
            db.Set<LifecyclePhaseEnvironment>().Add(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = environment.Id, TargetType = LifecyclePhaseEnvironmentTargetType.Optional });

            process.ProjectId = project.Id;
            release.ProjectDeploymentProcessSnapshotId = (await snapshots.SnapshotProcessFromIdAsync(process.Id)).Id;
            foreign.SpaceId = 2;
            foreignGroup.SpaceId = 2;
            foreignLifecycle.SpaceId = 2;
            db.Update(process);
            db.Update(release);
            db.Update(foreign);
            db.Update(foreignGroup);
            db.Update(foreignLifecycle);
            db.Set<DeploymentInterruption>().Add(interruption);
            db.Set<VariableScope>().Add(new VariableScope { VariableId = stored.Id, ScopeType = VariableScopeType.Environment, ScopeValue = scoped.Id.ToString() });
            var trigger = new ProjectTrigger
            {
                SpaceId = 1,
                ProjectId = project.Id,
                Name = "guard-trigger",
                TriggerType = ProjectTriggerTypes.DeploymentTarget,
                ActionType = ProjectTriggerActions.AutoDeploy,
                ConfigurationJson = JsonSerializer.Serialize(new { schemaVersion = 1, environmentIds = new[] { environment.Id } }),
                Revision = 1,
                ExecutionRevision = 1,
                ExecutionUserId = Allowed
            };
            db.Set<ProjectTrigger>().Add(trigger);
            await db.SaveChangesAsync();

            world = new World(environment.Id, doomed.Id, release.Id, interruption.Id, variableSet.Id, project.Id, foreign.Id, scoped.Id, process.Id, step.Id, group.Id, lifecycle.Id, foreignGroup.Id, foreignLifecycle.Id, trigger.Id);
        });

        await GrantAsync();

        return world;
    }

    // One script step run on the server: deployable to an environment with no machines.
    private static async Task<(DeploymentProcess Process, DeploymentStep Step)> DeployableProcessAsync(TestDataBuilder builder)
    {
        var process = await builder.CreateDeploymentProcessAsync();
        var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Say hello");
        var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Say hello", SpecialVariables.ActionTypes.Script);

        await builder.CreateStepPropertiesAsync(step.Id, (SpecialVariables.Step.RunOnServer, "true"));
        await builder.CreateActionPropertiesAsync(action.Id, (SpecialVariables.Action.ScriptBody, "echo hello"));

        return (process, step);
    }

    private async Task GrantAsync()
    {
        if (await ScalarAsync<long>($"SELECT count(*) FROM team_member WHERE user_id = {Allowed}") > 0) return;

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider, SquidDbContext>(async (teams, roles, scopedRoles, db) =>
        {
            db.Set<UserAccount>().Add(new UserAccount
            {
                Id = Allowed,
                UserName = "plan-preview-operator",
                NormalizedUserName = "PLAN-PREVIEW-OPERATOR",
                DisplayName = "Plan Preview Operator",
                PasswordHash = string.Empty
            });
            await db.SaveChangesAsync();

            var role = new UserRole { Name = "Everything but system administration", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            var team = new Team { Name = "plan-preview-team", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = Allowed });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 });

            var administration = new UserRole { Name = "System administration", IsBuiltIn = false };
            await roles.AddAsync(administration);
            await roles.SetPermissionsAsync(administration.Id, Enum.GetValues<Permission>().Select(p => p.ToString()).ToList());

            var administrators = new Team { Name = "plan-preview-administrators", SpaceId = 1 };
            await teams.AddAsync(administrators);
            await teams.AddMemberAsync(new TeamMember { TeamId = administrators.Id, UserId = Administrator });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = administrators.Id, UserRoleId = administration.Id, SpaceId = null });
        });
    }

    // ── Database snapshot ───────────────────────────────────────────────────

    /// <summary>
    /// Every row of every table, as text: a preview that wrote anything anywhere changes it. The one table left out is <c>server_replica</c>, which
    /// the replica heartbeat (a background timer of the container, not of any request) writes on its own schedule.
    /// </summary>
    private async Task<SortedDictionary<string, string>> SnapshotAsync()
    {
        var tables = await QueryAsync("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' AND table_name <> 'server_replica' ORDER BY table_name");
        var sql = string.Join(" UNION ALL ", tables.Select(t => $"SELECT '{t}', count(*)::text || ':' || md5(coalesce(string_agg(x::text, '|' ORDER BY x::text), '')) FROM \"{t}\" x"));
        var rows = await QueryPairsAsync(sql);

        return rows;
    }

    private Task<List<string>> QueryAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();

        while (await reader.ReadAsync()) values.Add(reader.GetString(0));

        return values;
    });

    private Task<SortedDictionary<string, string>> QueryPairsAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);

        while (await reader.ReadAsync()) values[reader.GetString(0)] = reader.GetString(1);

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
