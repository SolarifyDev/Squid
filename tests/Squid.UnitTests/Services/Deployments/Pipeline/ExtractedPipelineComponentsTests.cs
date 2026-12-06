using System;
using System.Collections.Generic;
using System.Linq;
using Squid.Core.Services.DeploymentExecution;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Deployments.Variable;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;

namespace Squid.UnitTests.Services.Deployments.Pipeline;

public class ExtractedPipelineComponentsTests
{
    [Fact]
    public void StepEligibilityEvaluator_DisabledStep_ReturnsFalse()
    {
        var step = new DeploymentStepDto { IsDisabled = true };

        var result = StepEligibilityEvaluator.ShouldExecuteStep(
            step,
            targetRoles: null,
            previousStepSucceeded: true);

        result.ShouldBeFalse();
    }

    [Fact]
    public void TargetStepMatcher_WithTargetRoles_FiltersTargets()
    {
        var step = new DeploymentStepDto
        {
            Properties = new List<DeploymentStepPropertyDto>
            {
                new()
                {
                    PropertyName = SpecialVariables.Step.TargetRoles,
                    PropertyValue = "web"
                }
            }
        };

        var targets = new List<DeploymentTargetContext>
        {
            new() { Machine = new Squid.Core.Persistence.Entities.Deployments.Machine { Roles = "[\"web\"]" } },
            new() { Machine = new Squid.Core.Persistence.Entities.Deployments.Machine { Roles = "[\"api\"]" } }
        };

        var result = TargetStepMatcher.FindMatchingTargetsForStep(step, targets);

        result.Count.ShouldBe(1);
        result[0].Machine.Roles.ShouldBe("[\"web\"]");
    }

    [Fact]
    public void EffectiveVariableBuilder_BuildActionVariables_AddsSelectedPackageVersion()
    {
        var effectiveVariables = new List<VariableDto>
        {
            new() { Name = "Base", Value = "1" }
        };

        var action = new DeploymentActionDto { Name = "Deploy Web" };
        var selectedPackages = new List<Squid.Core.Persistence.Entities.Deployments.ReleaseSelectedPackage>
        {
            new() { ActionName = "Deploy Web", Version = "1.2.3" }
        };

        var result = EffectiveVariableBuilder.BuildActionVariables(effectiveVariables, action, selectedPackages);

        result.ShouldContain(v => v.Name == "Base" && v.Value == "1");
        result.ShouldContain(v => v.Name == SpecialVariables.Action.PackageVersion && v.Value == "1.2.3");
    }

    // A secret step property reaches the agent like any other, but sensitive: every log masker hides its value and it is never echoed.
    [Fact]
    public void EffectiveVariableBuilder_BuildActionVariables_ASecretStepProperty_IsSensitive_AndOthersAreNot()
    {
        var action = new DeploymentActionDto
        {
            Name = "IIS",
            Properties =
            [
                new() { PropertyName = "Squid.Action.IISWebSite.ApplicationPoolPassword", PropertyValue = "pool-pw" },
                new() { PropertyName = "Squid.Action.IISWebSite.WebSiteName", PropertyValue = "Orders" }
            ]
        };

        var result = EffectiveVariableBuilder.BuildActionVariables([], action, []);

        result.Single(v => v.Name == "Squid.Action.IISWebSite.ApplicationPoolPassword").ShouldSatisfyAllConditions(v => v.Value.ShouldBe("pool-pw"), v => v.IsSensitive.ShouldBeTrue());
        result.Single(v => v.Name == "Squid.Action.IISWebSite.WebSiteName").IsSensitive.ShouldBeFalse();
    }

    [Fact]
    public void EffectiveVariableBuilder_BuildActionVariables_InjectsActionPropertiesAsVariables()
    {
        // Real failure mode from Deploy a Package live validation:
        // SkipIfAlreadyInstalled / purge / config-rewrite flags live on the action
        // properties bag. Calamari reads them as variables. If BuildActionVariables
        // only injects package version, those options never reach the agent and
        // operators see a full reinstall even when SkipIfAlreadyInstalled=True.
        var effectiveVariables = new List<VariableDto>
        {
            new() { Name = "Base", Value = "1" }
        };

        var action = new DeploymentActionDto
        {
            Name = "Deploy a Package",
            Properties = new List<DeploymentActionPropertyDto>
            {
                new() { PropertyName = "Squid.Action.Package.SkipIfAlreadyInstalled", PropertyValue = "True" },
                new() { PropertyName = "Squid.Action.Package.PurgeBeforeInstall", PropertyValue = "True" },
                new() { PropertyName = "Squid.Action.Package.FeedId", PropertyValue = "1" },
            }
        };

        var selectedPackages = new List<Squid.Core.Persistence.Entities.Deployments.ReleaseSelectedPackage>
        {
            new() { ActionName = "Deploy a Package", Version = "13.0.3", PackageReferenceName = "Newtonsoft.Json" }
        };

        var result = EffectiveVariableBuilder.BuildActionVariables(effectiveVariables, action, selectedPackages);

        result.ShouldContain(v => v.Name == "Base" && v.Value == "1");
        result.ShouldContain(v => v.Name == SpecialVariables.Action.PackageVersion && v.Value == "13.0.3");
        result.ShouldContain(v => v.Name == "Squid.Action.Package.SkipIfAlreadyInstalled" && v.Value == "True");
        result.ShouldContain(v => v.Name == "Squid.Action.Package.PurgeBeforeInstall" && v.Value == "True");
        result.ShouldContain(v => v.Name == "Squid.Action.Package.FeedId" && v.Value == "1");
    }

    [Fact]
    public void EffectiveVariableBuilder_BuildActionVariables_InjectsActionProperties_EvenWithoutSelectedPackage()
    {
        var effectiveVariables = new List<VariableDto>
        {
            new() { Name = "Base", Value = "1" }
        };

        var action = new DeploymentActionDto
        {
            Name = "Deploy a Package",
            Properties = new List<DeploymentActionPropertyDto>
            {
                new() { PropertyName = "Squid.Action.Package.SkipIfAlreadyInstalled", PropertyValue = "True" },
            }
        };

        var result = EffectiveVariableBuilder.BuildActionVariables(effectiveVariables, action, selectedPackages: null);

        result.ShouldContain(v => v.Name == "Base" && v.Value == "1");
        result.ShouldContain(v => v.Name == "Squid.Action.Package.SkipIfAlreadyInstalled" && v.Value == "True");
        result.ShouldNotContain(v => v.Name == SpecialVariables.Action.PackageVersion);
    }

    [Fact]
    public void ProcessSnapshotStepConverter_ConvertsAndSortsSteps()
    {
        var snapshot = new DeploymentProcessSnapshotDto
        {
            Id = 100,
            Data = new DeploymentProcessSnapshotDataDto
            {
                StepSnapshots = new List<DeploymentStepSnapshotDataDto>
                {
                    MakeStepSnapshot(2, "Second"),
                    MakeStepSnapshot(1, "First")
                }
            }
        };

        var result = ProcessSnapshotStepConverter.Convert(snapshot);

        result.Select(s => s.Name).ShouldBe(new[] { "First", "Second" });
        result[0].ProcessId.ShouldBe(100);
    }

    private static DeploymentStepSnapshotDataDto MakeStepSnapshot(int order, string name)
    {
        return new DeploymentStepSnapshotDataDto
        {
            Id = order,
            Name = name,
            StepOrder = order,
            StepType = "Action",
            Condition = "Success",
            IsRequired = true,
            IsDisabled = false,
            CreatedDate = DateTimeOffset.UtcNow,
            Properties = new Dictionary<string, string>(),
            ActionSnapshots = new List<DeploymentActionSnapshotDataDto>
            {
                new()
                {
                    Id = order * 10,
                    Name = $"Action-{order}",
                    ActionType = SpecialVariables.ActionTypes.Script,
                    ActionOrder = 1,
                    Properties = new Dictionary<string, string>()
                }
            }
        };
    }
}
