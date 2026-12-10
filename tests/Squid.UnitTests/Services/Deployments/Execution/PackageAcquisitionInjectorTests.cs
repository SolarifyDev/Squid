using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Execution;

public class PackageAcquisitionInjectorTests
{
    // === No packages → no injection ===

    [Fact]
    public void Inject_NoPackages_ReturnsOriginal()
    {
        var steps = new List<DeploymentStepDto> { BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage) };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, new List<ReleaseSelectedPackage>());

        result.Count.ShouldBe(1);
        result[0].Name.ShouldBe("Deploy");
    }

    [Fact]
    public void Inject_NullPackages_ReturnsOriginal()
    {
        var steps = new List<DeploymentStepDto> { BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage) };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, null);

        result.Count.ShouldBe(1);
    }

    // === Post-acquisition with packages → inject ===

    [Fact]
    public void Inject_HasPostAcquisitionPackages_InjectsAcquireStep()
    {
        var steps = new List<DeploymentStepDto> { BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage) };
        var packages = new List<ReleaseSelectedPackage> { new() { ActionName = "Deploy App" } };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(2);
        result[0].Name.ShouldBe("Acquire Packages");
        result[0].Actions[0].ActionType.ShouldBe(SpecialVariables.ActionTypes.TentaclePackage);
        result[1].Name.ShouldBe("Deploy");
    }

    [Fact]
    public void Inject_WindowsServiceActionWithSelectedPackage_InjectsAcquireStep()
    {
        var steps = new List<DeploymentStepDto>
        {
            BuildStep("Deploy Worker", "Deploy Worker", actionType: SpecialVariables.ActionTypes.DeployWindowsService)
        };
        var packages = new List<ReleaseSelectedPackage> { new() { ActionName = "Deploy Worker" } };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(2);
        result[0].Name.ShouldBe("Acquire Packages");
        result[0].Actions[0].ActionType.ShouldBe(SpecialVariables.ActionTypes.TentaclePackage);
        result[1].Actions[0].ActionType.ShouldBe(SpecialVariables.ActionTypes.DeployWindowsService);
    }

    // === Pre-acquisition steps skip injection ===

    [Fact]
    public void Inject_AllPreAcquisition_NoInjection()
    {
        var steps = new List<DeploymentStepDto>
        {
            BuildStep("Pre-Check", "Pre-Check Action", packageRequirement: SpecialVariables.PackageRequirements.BeforePackageAcquisition)
        };
        var packages = new List<ReleaseSelectedPackage> { new() { ActionName = "Pre-Check Action" } };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(1);
        result[0].Name.ShouldBe("Pre-Check");
    }

    // === HealthCheck then package → inject after health check ===

    [Fact]
    public void Inject_HealthCheckThenPackage_InjectsAfterHealthCheck()
    {
        var steps = new List<DeploymentStepDto>
        {
            BuildStep("Health Check", "HC Action", actionType: SpecialVariables.ActionTypes.HealthCheck),
            BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage)
        };
        var packages = new List<ReleaseSelectedPackage> { new() { ActionName = "Deploy App" } };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(3);
        result[0].Name.ShouldBe("Health Check");
        result[1].Name.ShouldBe("Acquire Packages");
        result[2].Name.ShouldBe("Deploy");
    }

    // === Manual then package → inject after manual ===

    [Fact]
    public void Inject_ManualThenPackage_InjectsAfterManual()
    {
        var steps = new List<DeploymentStepDto>
        {
            BuildStep("Manual Approval", "Manual Action", actionType: SpecialVariables.ActionTypes.Manual),
            BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage)
        };
        var packages = new List<ReleaseSelectedPackage> { new() { ActionName = "Deploy App" } };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(3);
        result[0].Name.ShouldBe("Manual Approval");
        result[1].Name.ShouldBe("Acquire Packages");
        result[2].Name.ShouldBe("Deploy");
    }

    // === Synthetic step identity ===

    [Fact]
    public void Inject_SyntheticStep_HasAcquirePackagesStepType()
    {
        var steps = new List<DeploymentStepDto>
        {
            BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage, stepOrder: 5)
        };
        var packages = new List<ReleaseSelectedPackage> { new() { ActionName = "Deploy App" } };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(2);
        result[0].Name.ShouldBe("Acquire Packages");
        result[0].StepType.ShouldBe("AcquirePackages");
        result[0].StepOrder.ShouldBe(0);
    }

    // === No action matches packages → no injection ===

    [Fact]
    public void Inject_NoMatchingActions_NoInjection()
    {
        var steps = new List<DeploymentStepDto> { BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage) };
        var packages = new List<ReleaseSelectedPackage> { new() { ActionName = "Other Action" } };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(1);
    }


    [Fact]
    public void Inject_KubernetesContainersSelectedPackage_DoesNotInjectAcquireStep()
    {
        // K8s container actions keep ReleaseSelectedPackage for image tag resolution,
        // but package content is pulled by the cluster (registry), not by Squid archive
        // acquisition. Injecting Acquire Packages would fail on Docker feeds / FeedId=0.
        var steps = new List<DeploymentStepDto>
        {
            BuildStep("Deploy K8s Containers", "Deploy demo", actionType: SpecialVariables.ActionTypes.KubernetesDeployContainers)
        };
        var packages = new List<ReleaseSelectedPackage>
        {
            new() { ActionName = "Deploy demo", PackageReferenceName = "demo-nginx", Version = "1.0.0", FeedId = 1 }
        };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(1);
        result[0].Name.ShouldBe("Deploy K8s Containers");
        result.ShouldNotContain(s => s.StepType == "AcquirePackages");
    }

    [Fact]
    public void Inject_TentaclePackageSelectedPackage_InjectsAcquireStep()
    {
        var steps = new List<DeploymentStepDto>
        {
            BuildStep("Deploy Package", "Deploy a Package", actionType: SpecialVariables.ActionTypes.TentaclePackage)
        };
        var packages = new List<ReleaseSelectedPackage>
        {
            new() { ActionName = "Deploy a Package", PackageReferenceName = "Acme.Web", Version = "1.0.0", FeedId = 1 }
        };

        var result = PackageAcquisitionInjector.InjectAcquisitionSteps(steps, packages);

        result.Count.ShouldBe(2);
        result[0].StepType.ShouldBe("AcquirePackages");
        result[1].Name.ShouldBe("Deploy Package");
    }

    // === Helpers ===

    // === The injected step runs on the server: it must not widen the targets the deployment checks ===

    [Fact]
    public void InjectedAcquireStep_RunsOnServer()
    {
        var result = PackageAcquisitionInjector.InjectAcquisitionSteps([BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage)], [new ReleaseSelectedPackage { ActionName = "Deploy App" }]);

        RunOnServerEvaluator.IsRunOnServer(result[0]).ShouldBeTrue();
    }

    [Fact]
    public void InjectedAcquireStep_KeepsTheRolesTheStepsTarget()
    {
        var deploy = WithRoles(BuildStep("Deploy", "Deploy App", actionType: SpecialVariables.ActionTypes.TentaclePackage), "web");

        var steps = PackageAcquisitionInjector.InjectAcquisitionSteps([deploy], [new ReleaseSelectedPackage { ActionName = "Deploy App" }]);

        DeploymentTargetFinder.CollectAllTargetRoles(steps).ShouldBe(["web"], ignoreOrder: true, customMessage: "the synthetic Acquire Packages step has no roles; counting it as a step that targets every machine makes the deployment check targets no step uses");
    }

    [Fact]
    public void InjectedAcquireStep_LeavesAServerOnlyDeploymentServerOnly()
    {
        var script = BuildStep("Run", "Run Script");
        script.Properties = [new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.RunOnServer, PropertyValue = "true" }];

        var steps = PackageAcquisitionInjector.InjectAcquisitionSteps([script], [new ReleaseSelectedPackage { ActionName = "Run Script" }]);

        RunOnServerEvaluator.IsEntireDeploymentServerOnly(steps, null).ShouldBeTrue();
    }

    private static DeploymentStepDto WithRoles(DeploymentStepDto step, string roles)
    {
        step.Properties = [new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.TargetRoles, PropertyValue = roles }];

        return step;
    }

    private static DeploymentStepDto BuildStep(string name, string actionName, string actionType = "Squid.Script", string packageRequirement = "", int stepOrder = 1)
    {
        return new DeploymentStepDto
        {
            Name = name,
            StepOrder = stepOrder,
            PackageRequirement = packageRequirement,
            Condition = "Success",
            StartTrigger = SpecialVariables.StartTriggers.StartAfterPrevious,
            Actions = new List<DeploymentActionDto>
            {
                new() { Name = actionName, ActionType = actionType, Properties = new List<DeploymentActionPropertyDto>() }
            }
        };
    }
}
