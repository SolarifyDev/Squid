using System.Collections.Generic;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.Deployments.Project;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Project;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.UnitTests.Services.Deployments.Targets;

/// <summary>
/// Pins how phase 4 applies the project "Transient Deployment Targets" setting to the
/// candidate targets: default (no settings) fails fast on an unavailable target and still
/// excludes unhealthy ones; explicit SkipAndContinue skips an unavailable target; DoNotExclude
/// keeps unhealthy targets.
/// </summary>
public class PrepareDeploymentPhaseTransientTargetTests
{
    private static Machine M(string name, MachineHealthStatus status) => new() { Name = name, HealthStatus = status };

    private static DeploymentTaskContext Context(string deploymentSettingsJson, params Machine[] targets) => new()
    {
        Deployment = new Deployment { Id = 1 },
        Project = new ProjectEntity { DeploymentSettingsJson = deploymentSettingsJson },
        AllTargets = targets.ToList()
    };

    private static string Json(UnavailableDeploymentTargetBehavior unavailable, UnhealthyDeploymentTargetBehavior unhealthy)
        => DeploymentSettingsSerializer.Serialize(new DeploymentSettingsDto
        {
            TransientDeploymentTargets = new TransientDeploymentTargetsDto
            {
                UnavailableDeploymentTargets = unavailable,
                UnhealthyDeploymentTargets = unhealthy
            }
        });

    [Fact]
    public void Default_NullSettings_FailsOnUnavailable()
    {
        // New fail-fast default: an unconfigured project with an unavailable target aborts
        // the deployment up front instead of silently skipping it and reporting success.
        var ctx = Context(null,
            M("healthy", MachineHealthStatus.Healthy),
            M("unavailable", MachineHealthStatus.Unavailable));

        Should.Throw<DeploymentTargetException>(() => PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, TargetRoleRequirement.AllMachines))
            .Message.ShouldContain("unavailable");
    }

    [Fact]
    public void Default_NullSettings_NoUnavailable_ExcludesUnhealthy()
    {
        // The unhealthy default (Exclude) is unchanged: with no unavailable target present,
        // unhealthy targets are still excluded and the deployment proceeds on the rest.
        var ctx = Context(null,
            M("healthy", MachineHealthStatus.Healthy),
            M("unhealthy", MachineHealthStatus.Unhealthy));

        PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, TargetRoleRequirement.AllMachines);

        ctx.AllTargets.Select(m => m.Name).ShouldBe(new[] { "healthy" });
        ctx.ExcludedByHealthTargets.Select(m => m.Name).ShouldBe(new[] { "unhealthy" });
    }

    [Fact]
    public void FailDeployment_UnavailableTarget_Throws()
    {
        var ctx = Context(
            Json(UnavailableDeploymentTargetBehavior.FailDeployment, UnhealthyDeploymentTargetBehavior.Exclude),
            M("healthy", MachineHealthStatus.Healthy),
            M("down", MachineHealthStatus.Unavailable));

        Should.Throw<DeploymentTargetException>(() => PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, TargetRoleRequirement.AllMachines))
            .Message.ShouldContain("down");
    }

    [Fact]
    public void DoNotExclude_UnhealthyTarget_IsKept()
    {
        var ctx = Context(
            Json(UnavailableDeploymentTargetBehavior.SkipAndContinue, UnhealthyDeploymentTargetBehavior.DoNotExclude),
            M("healthy", MachineHealthStatus.Healthy),
            M("sick", MachineHealthStatus.Unhealthy));

        PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, TargetRoleRequirement.AllMachines);

        ctx.AllTargets.Select(m => m.Name).ShouldBe(new[] { "healthy", "sick" });
    }

    [Fact]
    public void SkipAndContinue_UnavailableTarget_IsSkipped()
    {
        var ctx = Context(
            Json(UnavailableDeploymentTargetBehavior.SkipAndContinue, UnhealthyDeploymentTargetBehavior.Exclude),
            M("healthy", MachineHealthStatus.Healthy),
            M("down", MachineHealthStatus.Unavailable));

        PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, TargetRoleRequirement.AllMachines);

        ctx.AllTargets.Select(m => m.Name).ShouldBe(new[] { "healthy" });
        ctx.ExcludedByHealthTargets.Select(m => m.Name).ShouldBe(new[] { "down" });
    }

    // ── Role scoping: the policy applies only to targets the deployment would use ──

    [Fact]
    public void FailDeployment_UnavailableTargetWithUnmatchedRole_DoesNotFail()
    {
        // The reported bug: an unavailable target in the environment whose role NO step
        // targets must not trigger 'Fail deployment' — it is not a deployment target for
        // this release. The deployment below only targets the "web" role.
        var web = M("web-01", MachineHealthStatus.Healthy);
        web.Roles = DeploymentTargetFinder.SerializeRoles(new[] { "web" });

        var unrelatedDown = M("db-down", MachineHealthStatus.Unavailable);
        unrelatedDown.Roles = DeploymentTargetFinder.SerializeRoles(new[] { "db" });

        var ctx = Context(
            Json(UnavailableDeploymentTargetBehavior.FailDeployment, UnhealthyDeploymentTargetBehavior.Exclude),
            web, unrelatedDown);

        PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, TargetRoleRequirement.ForRoles(["web"]));

        ctx.AllTargets.Select(m => m.Name).ShouldBe(new[] { "web-01" },
            customMessage: "An unavailable target whose role no step targets must be ignored by the policy, not fail the deployment.");
    }

    [Fact]
    public void FailDeployment_UnavailableTargetWithMatchedRole_StillFails()
    {
        // The policy MUST still fire when the unavailable target IS a deployment target
        // (its role matches a step) — role scoping narrows the set, it doesn't disable the policy.
        var webDown = M("web-down", MachineHealthStatus.Unavailable);
        webDown.Roles = DeploymentTargetFinder.SerializeRoles(new[] { "web" });

        var ctx = Context(
            Json(UnavailableDeploymentTargetBehavior.FailDeployment, UnhealthyDeploymentTargetBehavior.Exclude),
            webDown);

        Should.Throw<DeploymentTargetException>(() => PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, TargetRoleRequirement.ForRoles(["web"])))
            .Message.ShouldContain("web-down");
    }

    [Fact]
    public void PackageStep_UnavailableTargetOfAnUnusedRole_DoesNotFailTheDeployment()
    {
        // Phase 4 injects the synthetic Acquire Packages step before it collects the step roles. The roles must still be the ones the
        // real steps target, or an unavailable machine no step uses (here win-real) fails a deployment its preview said was ready.
        var deploy = new DeploymentStepDto
        {
            Name = "Deploy package",
            Properties = [new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.TargetRoles, PropertyValue = "web" }],
            Actions = [new DeploymentActionDto { Name = "Deploy package", ActionType = SpecialVariables.ActionTypes.TentaclePackage, Properties = [] }]
        };
        var steps = PackageAcquisitionInjector.InjectAcquisitionSteps([deploy], [new ReleaseSelectedPackage { ActionName = "Deploy package" }]);

        var web = new Machine { Name = "web-1", HealthStatus = MachineHealthStatus.Healthy, Roles = "[\"web\"]" };
        var windows = new Machine { Name = "real windows", HealthStatus = MachineHealthStatus.Unavailable, Roles = "[\"win-real\"]" };
        var ctx = Context(null, web, windows);

        PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, DeploymentTargetFinder.ResolveTargetRoleRequirement(steps));

        ctx.AllTargets.ShouldBe([web]);
    }

    [Fact]
    public void NoTargetsNeeded_UnavailableTargets_DoNotFailAndAreKeptUntouched()
    {
        var web = new Machine { Name = "web-down", HealthStatus = MachineHealthStatus.Unavailable, Roles = "[\"web\"]" };
        var api = new Machine { Name = "api-down", HealthStatus = MachineHealthStatus.Unavailable, Roles = "[\"api\"]" };
        var ctx = Context(Json(UnavailableDeploymentTargetBehavior.FailDeployment, UnhealthyDeploymentTargetBehavior.Exclude), web, api);

        PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, TargetRoleRequirement.NoTargets);

        ctx.AllTargets.Count.ShouldBe(2);
        ctx.ExcludedByHealthTargets.ShouldBeNull();
    }

    [Fact]
    public void AllStepsRunOnServer_ResolvedRequirement_UnavailableRoleTaggedTargets_DoNotFail()
    {
        // The real resolved requirement for a process whose only step runs on the server but carries a role.
        var step = new DeploymentStepDto
        {
            Name = "server step",
            Properties =
            [
                new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.TargetRoles, PropertyValue = "web" },
                new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.RunOnServer, PropertyValue = "true" }
            ],
            Actions = [new DeploymentActionDto { Name = "a", ActionType = "Squid.Script", Properties = [] }]
        };
        var ctx = Context(null, new Machine { Name = "web-down", HealthStatus = MachineHealthStatus.Unavailable, Roles = "[\"web\"]" });

        PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, DeploymentTargetFinder.ResolveTargetRoleRequirement([step]));

        ctx.AllTargets.Count.ShouldBe(1);
    }

    [Fact]
    public void MixedServerAndRoleStep_ResolvedRequirement_StillFailsOnUnavailableTargetOfTheRoleStep()
    {
        DeploymentStepDto Step(string role, bool server) => new()
        {
            Name = role,
            Properties = [new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.TargetRoles, PropertyValue = role }, .. server ? new[] { new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.RunOnServer, PropertyValue = "true" } } : []],
            Actions = [new DeploymentActionDto { Name = "a", ActionType = "Squid.Script", Properties = [] }]
        };

        var webDown = new Machine { Name = "web-down", HealthStatus = MachineHealthStatus.Unavailable, Roles = "[\"web\"]" };
        var dbDown = new Machine { Name = "db-down", HealthStatus = MachineHealthStatus.Unavailable, Roles = "[\"db\"]" };
        var ctx = Context(null, webDown, dbDown);

        var ex = Should.Throw<DeploymentTargetException>(() => PrepareDeploymentPhase.ApplyTransientTargetPolicy(ctx, DeploymentTargetFinder.ResolveTargetRoleRequirement([Step("db", true), Step("web", false)])));

        ex.Message.ShouldContain("web-down");
        ex.Message.ShouldNotContain("db-down");
    }
}
