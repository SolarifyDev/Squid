using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Planning;
using Squid.Core.Services.DeploymentExecution.Planning.Exceptions;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Validation;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using Squid.Core.Services.DeploymentExecution.Ssh;

namespace Squid.UnitTests.Services.Deployments.Execution.Planning;

/// <summary>
/// Phase 6a — unit tests for <see cref="DeploymentPlanner"/>. Exercises step applicability,
/// role-based target matching, per-dispatch capability validation, global blocker
/// aggregation, and the Execute-mode throw behaviour.
/// </summary>
public class DeploymentPlannerTests
{
    private readonly CapabilityValidator _validator = new();
    private readonly Mock<IActionHandlerRegistry> _registry = new();
    private readonly Mock<IMachineRuntimeCapabilitiesCache> _capabilitiesCache = new();

    public DeploymentPlannerTests()
    {
        _registry.Setup(r => r.ResolveScope(It.IsAny<DeploymentActionDto>()))
            .Returns(ExecutionScope.TargetLevel);

        // Default: no handler resolved (so handler-static-requirements check is a no-op
        // for the existing test cases that didn't set this up). Tests that DO want to
        // exercise the new dimension can override _registry.Setup(r => r.Resolve(...)).
        _registry.Setup(r => r.Resolve(It.IsAny<DeploymentActionDto>()))
            .Returns((IActionHandler)null);

        // Default: empty capabilities cache (target is "unknown" → optimistic-allow
        // through the new validator dimension; matches pre-existing test assumptions).
        _capabilitiesCache.Setup(c => c.TryGet(It.IsAny<int>()))
            .Returns(MachineRuntimeCapabilities.Empty);
    }

    private DeploymentPlanner BuildPlanner() => new(_registry.Object, _validator, _capabilitiesCache.Object);

    // ---------- guard clauses -------------------------------------------

    [Fact]
    public async Task PlanAsync_NullRequest_Throws()
    {
        var planner = BuildPlanner();

        await Should.ThrowAsync<ArgumentNullException>(() =>
            planner.PlanAsync(null!, CancellationToken.None));
    }

    // ---------- happy path ----------------------------------------------

    [Fact]
    public async Task PlanAsync_SingleApplicableStep_ProducesDispatchPerTarget()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy", roles: "web");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[]
        {
            BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi),
            BuildTargetContext(2, "web-2", "web", CommunicationStyle.KubernetesApi)
        };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        plan.CanProceed.ShouldBeTrue();
        plan.Steps.Count.ShouldBe(1);

        var planned = plan.Steps[0];
        planned.Status.ShouldBe(PlannedStepStatus.Applicable);
        planned.MatchedTargets.Select(t => t.MachineId).ShouldBe(new[] { 1, 2 }, ignoreOrder: true);
        planned.Actions.Count.ShouldBe(1);
        planned.Dispatches.Count.ShouldBe(2);
        planned.Actions[0].Dispatches.All(d => d.Validation.IsValid).ShouldBeTrue();
    }

    // ---------- disabled / no-runnable / step-level / run-on-server ----

    [Fact]
    public async Task PlanAsync_DisabledStep_IsSkippedWithDisabledStatus()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.IsDisabled = true;
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[] { BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi) };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        plan.Steps.Single().Status.ShouldBe(PlannedStepStatus.Disabled);
        plan.BlockingReasons.ShouldBeEmpty();
    }

    [Fact]
    public async Task PlanAsync_StepWithActionSkippedById_IsMarkedNoRunnableActions()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[] { BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi) };
        var request = BuildRequest(PlanMode.Preview, [step], targets) with
        {
            SkipActionIds = new HashSet<int> { 100 }
        };

        var plan = await BuildPlanner().PlanAsync(request, CancellationToken.None);

        plan.Steps.Single().Status.ShouldBe(PlannedStepStatus.NoRunnableActions);
    }

    [Fact]
    public async Task PlanAsync_AStepWhoseEveryActionTheRequestSkips_IsSkippedByRequest_NamingTheActions()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var request = BuildRequest(PlanMode.Preview, [step], [BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi)]) with { SkipActionIds = new HashSet<int> { 100 } };

        var planned = (await BuildPlanner().PlanAsync(request, CancellationToken.None)).Steps.Single();

        planned.IsSkippedByRequest.ShouldBeTrue();
        planned.SkippedActions.ShouldBe([new PlannedSkippedAction(100, "Run")]);
    }

    [Fact]
    public async Task PlanAsync_AStepThatDoesNotApplyForAnotherReason_IsNotSaidToBeSkippedByRequest_EvenIfASkippedActionIsInIt()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        var disabled = BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run");
        disabled.IsDisabled = true;
        step.Actions.Add(disabled);

        var request = BuildRequest(PlanMode.Preview, [step], [BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi)]) with { SkipActionIds = new HashSet<int> { 100 } };

        var planned = (await BuildPlanner().PlanAsync(request, CancellationToken.None)).Steps.Single();

        planned.Status.ShouldBe(PlannedStepStatus.NoRunnableActions);
        planned.IsSkippedByRequest.ShouldBeFalse("the action was disabled anyway: nothing the request asked changed what runs");
    }

    [Fact]
    public async Task PlanAsync_ASkippedActionInAStepThatStillRuns_IsListedOnTheStep_AndTheStepIsNotSkippedByRequest()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));
        step.Actions.Add(BuildAction(id: 101, order: 2, actionType: SpecialVariables.ActionTypes.Script, name: "Notify"));

        var request = BuildRequest(PlanMode.Preview, [step], [BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi)]) with { SkipActionIds = new HashSet<int> { 101 } };

        var planned = (await BuildPlanner().PlanAsync(request, CancellationToken.None)).Steps.Single();

        planned.Status.ShouldBe(PlannedStepStatus.Applicable);
        planned.IsSkippedByRequest.ShouldBeFalse();
        planned.SkippedActions.ShouldBe([new PlannedSkippedAction(101, "Notify")]);
    }

    [Fact]
    public async Task PlanAsync_WithNothingToSkip_ListsNoSkippedActions()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var planned = (await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], [BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi)]), CancellationToken.None)).Steps.Single();

        (planned.IsSkippedByRequest, planned.SkippedActions.Count).ShouldBe((false, 0));
    }

    [Fact]
    public async Task PlanAsync_AllActionsStepLevel_StepLevelOnlyNoDispatches()
    {
        var step = BuildStep(id: 10, order: 1, name: "Manual");
        var action = BuildAction(id: 100, order: 1, actionType: "Squid.ManualIntervention", name: "Approve");
        step.Actions.Add(action);

        _registry.Setup(r => r.ResolveScope(action)).Returns(ExecutionScope.StepLevel);

        var targets = new[] { BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi) };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        var planned = plan.Steps.Single();
        planned.Status.ShouldBe(PlannedStepStatus.StepLevelOnly);
        planned.Actions.Count.ShouldBe(1);
        planned.Actions[0].IsStepLevel.ShouldBeTrue();
        planned.Dispatches.Count.ShouldBe(0);
    }

    [Fact]
    public async Task PlanAsync_RunOnServerStep_IsMarkedRunOnServer()
    {
        var step = BuildStep(id: 10, order: 1, name: "ServerSide");
        step.Properties.Add(new DeploymentStepPropertyDto
        {
            PropertyName = SpecialVariables.Step.RunOnServer,
            PropertyValue = "true"
        });
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[] { BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi) };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        var planned = plan.Steps.Single();
        planned.Status.ShouldBe(PlannedStepStatus.RunOnServer);
        planned.Dispatches.Count.ShouldBe(0);
        plan.BlockingReasons.ShouldBeEmpty();
    }

    // ---------- role matching -------------------------------------------

    [Fact]
    public async Task PlanAsync_StepRequiresRoles_OnlyMatchingTargetsDispatched()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy", roles: "web");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[]
        {
            BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi),
            BuildTargetContext(2, "db-1", "db", CommunicationStyle.KubernetesApi)
        };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        var planned = plan.Steps.Single();
        planned.MatchedTargets.Count.ShouldBe(1);
        planned.MatchedTargets[0].MachineId.ShouldBe(1);
        planned.Dispatches.Count.ShouldBe(1);
    }

    // ---------- preview == runtime target consistency -------------------

    [Theory]
    [InlineData(PlanMode.Preview)]
    [InlineData(PlanMode.Execute)]
    public async Task OrdinaryDeployment_HistoricalActionRolesDoNotRestrictStepTargets(PlanMode mode)
    {
        var step = BuildStep(10, 1, "Deploy", "app");
        var action = BuildAction(100, 1, SpecialVariables.ActionTypes.Script, "Web");
        action.MachineRoles = ["web"];
        step.Actions = [action];
        var target = BuildTargetContext(1, "first", "app,db", CommunicationStyle.KubernetesApi);

        var plan = await BuildPlanner().PlanAsync(BuildRequest(mode, [step], [target]), CancellationToken.None);

        plan.Steps.Single().MatchedTargets.Single().MachineId.ShouldBe(1);
        plan.Steps.Single().Dispatches.Single().Target.MachineId.ShouldBe(1);
        plan.BlockingReasons.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(PlanMode.Preview)]
    [InlineData(PlanMode.Execute)]
    public async Task EnabledActionRoles_NarrowEachDispatchAndTheStepTargetUnion(PlanMode mode)
    {
        var step = BuildStep(10, 1, "Deploy", "app");
        var web = BuildAction(100, 1, SpecialVariables.ActionTypes.Script, "Web");
        var db = BuildAction(101, 2, SpecialVariables.ActionTypes.Script, "Database");
        web.MachineRoles = ["WEB", "other"];
        db.MachineRoles = ["db"];
        step.Actions = [web, db];
        var targets = new[]
        {
            BuildTargetContext(1, "first", "app,web", CommunicationStyle.KubernetesApi),
            BuildTargetContext(2, "second", "app,db", CommunicationStyle.KubernetesApi),
            BuildTargetContext(3, "third", "app", CommunicationStyle.KubernetesApi),
            BuildTargetContext(4, "fourth", "db", CommunicationStyle.KubernetesApi)
        };
        targets[2].Transport = null; // An excluded pair must not introduce a transport blocker.

        var plan = await BuildPlanner().PlanAsync(BuildRequest(mode, [step], targets) with { ApplyActionMachineRoles = true }, CancellationToken.None);
        var planned = plan.Steps.Single();
        planned.MatchedTargets.Select(t => t.MachineId).ShouldBe([1, 2]);
        planned.Actions[0].Dispatches.Single().Target.MachineId.ShouldBe(1);
        planned.Actions[1].Dispatches.Single().Target.MachineId.ShouldBe(2);
        plan.BlockingReasons.ShouldBeEmpty();
    }

    [Fact]
    public async Task ActionRoles_NoMatchingActionDoesNotAdvertiseAnEmptyDispatchAsApplicable()
    {
        var step = BuildStep(10, 1, "Deploy", "app");
        var action = BuildAction(100, 1, SpecialVariables.ActionTypes.Script, "Web");
        action.MachineRoles = ["web"];
        step.Actions = [action];
        var target = BuildTargetContext(1, "first", "app,db", CommunicationStyle.KubernetesApi);

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], [target]) with { ApplyActionMachineRoles = true }, CancellationToken.None);
        plan.Steps.Single().Status.ShouldBe(PlannedStepStatus.NoMatchingTargets);
        plan.Steps.Single().MatchedTargets.ShouldBeEmpty();
        plan.BlockingReasons.ShouldContain(b => b.Code == PlanBlockingReasonCodes.NoMatchingTargets && b.Message.Contains("action", System.StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("web")]      // scoped: only web targets
    [InlineData("web,db")]   // scoped: multiple roles
    [InlineData(null)]       // unscoped: matches all
    [InlineData("   ")]      // whitespace-only roles → unscoped (the edge the two old matchers disagreed on)
    public async Task PreviewMatchedTargets_EqualExecutorRuntimeMatch(string roles)
    {
        // The machines a preview reports as matched MUST be exactly the machines
        // the executor's runtime resolution selects — they now share StepRoleMatcher.
        var step = BuildStep(id: 10, order: 1, name: "Deploy", roles: roles);
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new List<DeploymentTargetContext>
        {
            BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi),
            BuildTargetContext(2, "db-1", "db", CommunicationStyle.KubernetesApi),
            BuildTargetContext(3, "web-2", "web", CommunicationStyle.KubernetesApi)
        };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);
        var previewMatched = plan.Steps.Single().MatchedTargets.Select(t => t.MachineId).OrderBy(id => id).ToList();

        var runtimeMatched = TargetStepMatcher.FindMatchingTargetsForStep(step, targets)
            .Select(tc => tc.Machine.Id).OrderBy(id => id).ToList();

        runtimeMatched.ShouldBe(previewMatched,
            customMessage: "Preview-matched machines MUST equal the executor's runtime match — one source of truth (StepRoleMatcher).");
    }

    [Fact]
    public async Task PlanAsync_NoTargetMatchesRequiredRoles_EmitsBlockerAndMarksStepNoMatchingTargets()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy", roles: "payments");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[]
        {
            BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi),
            BuildTargetContext(2, "db-1", "db", CommunicationStyle.KubernetesApi)
        };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        plan.Steps.Single().Status.ShouldBe(PlannedStepStatus.NoMatchingTargets);

        var blocker = plan.BlockingReasons.ShouldHaveSingleItem();
        blocker.Code.ShouldBe(PlanBlockingReasonCodes.NoMatchingTargets);
        blocker.StepId.ShouldBe(10);
    }

    [Fact]
    public async Task PlanAsync_NoMatchingTargets_StillCarriesRunnableActionsForStepLevelExecution()
    {
        // Phase 6c-iii: the executor consumes planned.Actions to decide what to run — even on
        // NoMatchingTargets we must carry the runnable actions so step-level actions
        // (e.g. Manual Intervention) can still fire.
        var step = BuildStep(id: 10, order: 1, name: "Approve", roles: "payments");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[]
        {
            BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi)
        };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        var planned = plan.Steps.Single();
        planned.Status.ShouldBe(PlannedStepStatus.NoMatchingTargets);
        planned.Actions.Count.ShouldBe(1);
        planned.Actions[0].ActionId.ShouldBe(100);
        planned.Actions[0].Dispatches.ShouldBeEmpty();
        planned.MatchedTargets.ShouldBeEmpty();
    }

    // ---------- no candidate targets at all -----------------------------

    [Fact]
    public async Task PlanAsync_TargetLevelStepButEmptyCandidatePool_EmitsNoSelectedMachinesBlocker()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy", roles: "web");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var plan = await BuildPlanner().PlanAsync(
            BuildRequest(PlanMode.Preview, [step], Array.Empty<DeploymentTargetContext>()),
            CancellationToken.None);

        plan.BlockingReasons
            .ShouldContain(r => r.Code == PlanBlockingReasonCodes.NoSelectedMachines);
    }

    // ---------- capability validation -----------------------------------

    [Fact]
    public async Task PlanAsync_TargetTransportRejectsActionType_EmitsCapabilityViolationBlocker()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: "Squid.HelmChartUpgrade", name: "Upgrade"));

        var caps = new TransportCapabilities
        {
            SupportedActionTypes = TransportCapabilities.ActionTypes(SpecialVariables.ActionTypes.Script),
            SupportedSyntaxes = TransportCapabilities.Syntaxes(ScriptSyntax.Bash)
        };

        var targets = new[] { BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi, caps) };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        var planned = plan.Steps.Single();
        planned.Status.ShouldBe(PlannedStepStatus.Applicable);
        planned.Actions[0].Dispatches[0].Validation.IsValid.ShouldBeFalse();
        planned.Actions[0].Dispatches[0].Validation.Violations
            .ShouldContain(v => v.Code == ViolationCodes.UnsupportedActionType);

        plan.BlockingReasons
            .ShouldContain(r => r.Code == PlanBlockingReasonCodes.CapabilityViolation
                             && r.Detail == ViolationCodes.UnsupportedActionType);
    }

    [Fact]
    public async Task PlanAsync_TargetTransportMissing_EmitsTransportUnresolvedBlocker()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targetContext = new DeploymentTargetContext
        {
            Machine = new Machine { Id = 1, Name = "web-1", Roles = "[\"web\"]" },
            CommunicationStyle = CommunicationStyle.KubernetesApi,
            Transport = null
        };

        var plan = await BuildPlanner().PlanAsync(
            BuildRequest(PlanMode.Preview, [step], new[] { targetContext }),
            CancellationToken.None);

        plan.BlockingReasons
            .ShouldContain(r => r.Code == PlanBlockingReasonCodes.TransportUnresolved && r.MachineId == 1);
    }

    // ---------- Execute-mode throw path --------------------------------

    [Fact]
    public async Task PlanAsync_ExecuteModeWithBlockers_Throws()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy", roles: "payments");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[] { BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi) };

        var ex = await Should.ThrowAsync<DeploymentPlanValidationException>(() =>
            BuildPlanner().PlanAsync(BuildRequest(PlanMode.Execute, [step], targets), CancellationToken.None));

        ex.Plan.Mode.ShouldBe(PlanMode.Execute);
        ex.Reasons.ShouldContain(r => r.Code == PlanBlockingReasonCodes.NoMatchingTargets);
    }

    [Fact]
    public async Task PlanAsync_PreviewModeWithBlockers_DoesNotThrow()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy", roles: "payments");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[] { BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi) };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        plan.CanProceed.ShouldBeFalse();
        plan.BlockingReasons.ShouldNotBeEmpty();
    }

    // ---------- step ordering and multi-step ---------------------------

    [Fact]
    public async Task PlanAsync_MultipleSteps_AreReturnedInStepOrder()
    {
        var stepB = BuildStep(id: 20, order: 2, name: "Second");
        stepB.Actions.Add(BuildAction(id: 200, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var stepA = BuildStep(id: 10, order: 1, name: "First");
        stepA.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var targets = new[] { BuildTargetContext(1, "web-1", "web", CommunicationStyle.KubernetesApi) };

        var plan = await BuildPlanner().PlanAsync(
            BuildRequest(PlanMode.Preview, [stepB, stepA], targets),
            CancellationToken.None);

        plan.Steps.Select(s => s.StepId).ShouldBe(new[] { 10, 20 });
    }

    // ---------- candidate targets view ---------------------------------

    [Fact]
    public async Task PlanAsync_CandidateTargets_SortedByNameAndIncludeRoles()
    {
        var targets = new[]
        {
            BuildTargetContext(2, "zzz", "web", CommunicationStyle.KubernetesApi),
            BuildTargetContext(1, "aaa", "web,db", CommunicationStyle.KubernetesApi)
        };

        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run"));

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        plan.CandidateTargets.Select(t => t.MachineName).ShouldBe(new[] { "aaa", "zzz" });
        plan.CandidateTargets[0].Roles.ShouldBe(new[] { "db", "web" });
    }

    // ---------- SSH transport capability scenarios -----------------------

    [Fact]
    public async Task PlanAsync_SshTargetWithHelmAction_EmitsUnsupportedActionTypeViolation()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: "Squid.HelmChartUpgrade", name: "Helm Upgrade"));

        var targets = new[] { BuildTargetContext(1, "ssh-prod-1", "web", CommunicationStyle.Ssh, SshTransport.Capability) };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        var dispatch = plan.Steps.Single().Actions.Single().Dispatches.Single();
        dispatch.Validation.IsValid.ShouldBeFalse();
        dispatch.Validation.Violations.ShouldContain(v => v.Code == ViolationCodes.UnsupportedActionType);

        plan.BlockingReasons.ShouldContain(r =>
            r.Code == PlanBlockingReasonCodes.CapabilityViolation
            && r.Detail == ViolationCodes.UnsupportedActionType);
    }

    [Fact]
    public async Task PlanAsync_MixedTargets_OnlySshTargetHasViolation()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: "Squid.HelmChartUpgrade", name: "Helm Upgrade"));

        var targets = new[]
        {
            BuildTargetContext(1, "k8s-web-1", "web", CommunicationStyle.KubernetesApi),
            BuildTargetContext(2, "ssh-web-1", "web", CommunicationStyle.Ssh, SshTransport.Capability)
        };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        var dispatches = plan.Steps.Single().Actions.Single().Dispatches;
        dispatches.Count.ShouldBe(2);

        var k8sDispatch = dispatches.Single(d => d.Target.MachineId == 1);
        var sshDispatch = dispatches.Single(d => d.Target.MachineId == 2);

        k8sDispatch.Validation.IsValid.ShouldBeTrue();
        sshDispatch.Validation.IsValid.ShouldBeFalse();
        sshDispatch.Validation.Violations.ShouldContain(v => v.Code == ViolationCodes.UnsupportedActionType);
    }

    [Fact]
    public async Task PlanAsync_SshTargetWithScriptAction_NoViolation()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: SpecialVariables.ActionTypes.Script, name: "Run Script"));

        var targets = new[] { BuildTargetContext(1, "ssh-prod-1", "web", CommunicationStyle.Ssh, SshTransport.Capability) };

        var plan = await BuildPlanner().PlanAsync(BuildRequest(PlanMode.Preview, [step], targets), CancellationToken.None);

        var dispatch = plan.Steps.Single().Actions.Single().Dispatches.Single();
        dispatch.Validation.IsValid.ShouldBeTrue();

        plan.BlockingReasons.Where(r => r.Code == PlanBlockingReasonCodes.CapabilityViolation).ShouldBeEmpty();
    }

    [Fact]
    public async Task PlanAsync_ExecuteModeWithSshCapabilityViolation_Throws()
    {
        var step = BuildStep(id: 10, order: 1, name: "Deploy");
        step.Actions.Add(BuildAction(id: 100, order: 1, actionType: "Squid.HelmChartUpgrade", name: "Helm Upgrade"));

        var targets = new[] { BuildTargetContext(1, "ssh-prod-1", "web", CommunicationStyle.Ssh, SshTransport.Capability) };

        var ex = await Should.ThrowAsync<DeploymentPlanValidationException>(() =>
            BuildPlanner().PlanAsync(BuildRequest(PlanMode.Execute, [step], targets), CancellationToken.None));

        ex.Plan.Mode.ShouldBe(PlanMode.Execute);
        ex.Reasons.ShouldContain(r => r.Code == PlanBlockingReasonCodes.CapabilityViolation);
    }

    // ---------- helpers ------------------------------------------------

    private static DeploymentPlanRequest BuildRequest(
        PlanMode mode,
        IReadOnlyList<DeploymentStepDto> steps,
        IReadOnlyList<DeploymentTargetContext> targets) => new()
    {
        Mode = mode,
        ReleaseId = 1,
        EnvironmentId = 100,
        ChannelId = 200,
        DeploymentProcessSnapshotId = 999,
        Steps = steps,
        Variables = Array.Empty<VariableDto>(),
        TargetContexts = targets
    };

    private static DeploymentStepDto BuildStep(int id, int order, string name, string roles = null)
    {
        var step = new DeploymentStepDto
        {
            Id = id,
            StepOrder = order,
            Name = name,
            Properties = new List<DeploymentStepPropertyDto>(),
            Actions = new List<DeploymentActionDto>()
        };

        if (!string.IsNullOrEmpty(roles))
        {
            step.Properties.Add(new DeploymentStepPropertyDto
            {
                PropertyName = SpecialVariables.Step.TargetRoles,
                PropertyValue = roles
            });
        }

        return step;
    }

    private static DeploymentActionDto BuildAction(int id, int order, string actionType, string name) => new()
    {
        Id = id,
        ActionOrder = order,
        ActionType = actionType,
        Name = name
    };

    private static DeploymentTargetContext BuildTargetContext(
        int machineId,
        string machineName,
        string roles,
        CommunicationStyle style,
        ITransportCapabilities capabilities = null)
    {
        var caps = capabilities ?? new TransportCapabilities
        {
            SupportedSyntaxes = TransportCapabilities.Syntaxes(ScriptSyntax.Bash)
        };

        var transport = new Mock<IDeploymentTransport>();
        transport.SetupGet(t => t.CommunicationStyle).Returns(style);
        transport.SetupGet(t => t.Capabilities).Returns(caps);

        return new DeploymentTargetContext
        {
            Machine = new Machine
            {
                Id = machineId,
                Name = machineName,
                Roles = $"[{string.Join(",", roles.Split(',').Select(r => $"\"{r.Trim()}\""))}]"
            },
            CommunicationStyle = style,
            Transport = transport.Object
        };
    }
}
