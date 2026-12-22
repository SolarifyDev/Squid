using System.Collections.Generic;
using System.Linq;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Targets;

/// <summary>
/// Pins the three-way answer to "which targets does this process need": none (every enabled step runs on
/// the server or is step-level), every machine (an enabled step has no roles), or a set of roles. The empty
/// role set used to stand for both "none" and "all", which is what made an all-run-on-server process look
/// like it targeted every machine.
/// </summary>
public class TargetRoleRequirementTests
{
    private static DeploymentStepDto Step(string roles = null, bool runOnServer = false, bool disabled = false, params string[] actionTypes)
    {
        var step = new DeploymentStepDto
        {
            Name = "step",
            IsDisabled = disabled,
            Properties = new List<DeploymentStepPropertyDto>(),
            Actions = (actionTypes.Length == 0 ? new[] { "Squid.Script" } : actionTypes).Select(t => new DeploymentActionDto { Name = t, ActionType = t, Properties = new List<DeploymentActionPropertyDto>() }).ToList()
        };

        if (roles != null) step.Properties.Add(new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.TargetRoles, PropertyValue = roles });
        if (runOnServer) step.Properties.Add(new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.RunOnServer, PropertyValue = "true" });

        return step;
    }

    private static ExecutionScope Scope(DeploymentActionDto action) => action.ActionType == "Squid.ManualIntervention" ? ExecutionScope.StepLevel : ExecutionScope.TargetLevel;

    private static TargetRoleRequirement Resolve(params DeploymentStepDto[] steps) => DeploymentTargetFinder.ResolveTargetRoleRequirement(steps.ToList(), Scope);

    [Fact]
    public void AllEnabledStepsRunOnServer_NeedsNoTargets_EvenWhenTheStepCarriesARole()
    {
        var requirement = Resolve(Step("web", runOnServer: true), Step(null, runOnServer: true));

        requirement.NeedsTargets.ShouldBeFalse();
        requirement.ShouldBe(TargetRoleRequirement.NoTargets);
    }

    [Fact]
    public void RunOnServerPlusStepLevelOnly_NeedsNoTargets()
    {
        Resolve(Step(null, runOnServer: true), Step(null, false, false, "Squid.ManualIntervention")).NeedsTargets.ShouldBeFalse();
    }

    [Fact]
    public void OnlyDisabledOrNoSteps_NeedsNoTargets()
    {
        Resolve(Step("web", disabled: true)).NeedsTargets.ShouldBeFalse();
        DeploymentTargetFinder.ResolveTargetRoleRequirement([], Scope).NeedsTargets.ShouldBeFalse();
        DeploymentTargetFinder.ResolveTargetRoleRequirement(null, Scope).NeedsTargets.ShouldBeFalse();
    }

    [Fact]
    public void RoleLessEnabledStep_TargetsEveryMachine()
    {
        var requirement = Resolve(Step(null));

        requirement.NeedsTargets.ShouldBeTrue();
        requirement.Roles.ShouldBeEmpty();
        requirement.ShouldBe(TargetRoleRequirement.AllMachines);
    }

    [Fact]
    public void RoleLessStep_BesideRoleStepsAndServerSteps_StillTargetsEveryMachine()
    {
        Resolve(Step("web"), Step(null, runOnServer: true), Step(null)).ShouldBe(TargetRoleRequirement.AllMachines);
    }

    [Fact]
    public void MixedServerAndRoleSteps_RequiresOnlyTheTargetStepRoles()
    {
        var requirement = Resolve(Step("db", runOnServer: true), Step("web,api"), Step("web", disabled: true));

        requirement.NeedsTargets.ShouldBeTrue();
        requirement.Roles.OrderBy(r => r).ShouldBe(["api", "web"]);
    }

    [Fact]
    public void CollectAllTargetRoles_StillReturnsTheRolesOnly_ForExistingCallers()
    {
        DeploymentTargetFinder.CollectAllTargetRoles([Step("web", runOnServer: true)], Scope).ShouldBeEmpty();
        DeploymentTargetFinder.CollectAllTargetRoles([Step("web"), Step("api")], Scope).OrderBy(r => r).ShouldBe(["api", "web"]);
    }
}
