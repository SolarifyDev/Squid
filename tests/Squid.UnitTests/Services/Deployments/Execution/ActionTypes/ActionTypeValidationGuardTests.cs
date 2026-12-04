using System.Linq;
using System.Reflection;
using System.Text;
using Squid.Core.Extensions;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Publishing.Recipes;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// Drift guards between the spec, its validator and the backend: every value the spec offers is one the validator accepts and the handler's
/// own parser reads as meant (A4.5); every example passes the validator as an AI agent's step and builds an execution intent through the real
/// handler (A4.6); the type aliases are declared once; and the steps Squid writes itself (publishing recipes) pass as an agent's would.
/// </summary>
public class ActionTypeValidationGuardTests
{
    // ── A4.5: defaults and allowed values ───────────────────────────────────

    [Theory]
    [MemberData(nameof(ActionTypeCatalog.SpecTypes), MemberType = typeof(ActionTypeCatalog))]
    public void Validator_AcceptsEveryDefaultAndAllowedValue_OfEveryProperty(string actionType)
    {
        foreach (var property in ActionTypeCatalog.Spec(actionType).Properties)
        {
            var offered = (property.AllowedValues?.Select(v => v.Value) ?? []).Append(property.Default).Where(v => v != null);

            foreach (var value in offered)
                ActionPropertiesValidator.IsAccepted(property, value).ShouldBeTrue($"{actionType} {property.Key}: the spec offers '{value}' but the validator refuses it");
        }
    }

    [Fact]
    public void ContainersResourceType_EveryAllowedValue_SelectsItsOwnGenerator_AndTheDefaultIsWhatUnsetMeans()
    {
        var expected = new Dictionary<string, string> { ["Deployment"] = "deployment.yaml", ["StatefulSet"] = "statefulset.yaml", ["DaemonSet"] = "daemonset.yaml", ["Job"] = "job.yaml" };
        var property = ActionTypeCatalog.Property(SpecialVariables.ActionTypes.KubernetesDeployContainers, "Squid.Action.KubernetesContainers.DeploymentResourceType");

        property.AllowedValues.Select(v => v.Value).ShouldBe(expected.Keys, ignoreOrder: true);

        foreach (var value in expected.Keys)
            ContainersFiles(("Squid.Action.KubernetesContainers.DeploymentResourceType", value)).ShouldContain(expected[value], value);

        ContainersFiles().ShouldContain(expected[property.Default]);
    }

    [Fact]
    public void ContainersDeploymentStyle_EveryAllowedValue_IsHonoured_AndTheDefaultIsWhatUnsetMeans()
    {
        var property = ActionTypeCatalog.Property(SpecialVariables.ActionTypes.KubernetesDeployContainers, "Squid.Action.KubernetesContainers.DeploymentStyle");

        foreach (var value in new[] { "RollingUpdate", "Recreate" })
            DeploymentYaml(("Squid.Action.KubernetesContainers.DeploymentStyle", value)).ShouldContain($"type: {value}", customMessage: value);

        ContainersFiles(("Squid.Action.KubernetesContainers.DeploymentStyle", "BlueGreen")).ShouldNotContain("deployment.yaml", "BlueGreen renders a slot-switching script instead of one Deployment");
        DeploymentYaml().ShouldContain($"type: {property.Default}");
        property.AllowedValues.Select(v => v.Value).ShouldBe(["RollingUpdate", "Recreate", "BlueGreen"], ignoreOrder: true);
    }

    [Theory]
    [InlineData("Squid.Action.Helm.ResetValues")]
    [InlineData("Squid.Action.Helm.Wait")]
    [InlineData("Squid.Action.Helm.WaitForJobs")]
    public async Task HelmFlags_TrueAndFalseAreRead_AndTheDefaultIsWhatUnsetMeans(string key)
    {
        var property = ActionTypeCatalog.Property(SpecialVariables.ActionTypes.HelmChartUpgrade, key);

        (await HelmFlagAsync(key, null)).ShouldBe(bool.Parse(property.Default), "the spec default must be what an unset key means");
        (await HelmFlagAsync(key, ActionPropertySpecs.True)).ShouldBeTrue();
        (await HelmFlagAsync(key, ActionPropertySpecs.False)).ShouldBeFalse();
    }

    // The status check and server-side apply readers compare the value ordinally with "True": any other spelling silently turns them off,
    // which is why only the declared spelling is accepted from people and an agent's spelling is rewritten to it.
    [Theory]
    [InlineData("True", true)]
    [InlineData("true", false)]
    [InlineData("TRUE", false)]
    [InlineData("enabled", false)]
    public void StatusCheckAndServerSideApplyReaders_TurnOnOnlyForTheDeclaredSpelling(string value, bool on)
    {
        var statusCheck = ContainersAction((KubernetesProperties.ObjectStatusCheck, value));
        var serverSide = ContainersAction((KubernetesProperties.ServerSideApplyEnabled, value), (KubernetesProperties.ServerSideApplyForceConflicts, value));

        KubernetesApplyIntentFactory.ReadObjectStatusCheck(statusCheck).ObjectStatusCheck.ShouldBe(on);
        var manifests = new Dictionary<string, byte[]> { ["deployment.yaml"] = Encoding.UTF8.GetBytes("kind: Deployment\nmetadata:\n  name: web\n") };

        string.IsNullOrEmpty(KubernetesResourceWaitBuilder.BuildWaitScript(manifests, statusCheck, "default", ScriptSyntax.Bash)).ShouldBe(!on);
        KubernetesApplyIntentFactory.ReadServerSideApply(serverSide).ServerSideApply.ShouldBe(on);
        KubernetesApplyIntentFactory.ReadServerSideApply(serverSide).ForceConflicts.ShouldBe(on);
        KubernetesApplyCommandBuilder.Build("manifests", serverSide, ScriptSyntax.Bash).Contains("--server-side").ShouldBe(on);
    }

    // ── A4.6: every example is a valid agent step that builds an intent ─────

    [Theory]
    [MemberData(nameof(SupportedTypes))]
    public void Example_PassesTheValidator_AsAnAiAgentsStep(string actionType)
    {
        var errors = ActionSpecChecks.For(aiAgent: true).AgentErrors(new object(), [ExampleAction(actionType)], "Step.Actions");

        errors.ShouldBeEmpty(string.Join("; ", errors.Select(e => $"{e.Field}: {e.Message}")));
    }

    [Theory]
    [MemberData(nameof(SupportedTypes))]
    public async Task Example_BuildsAnExecutionIntent_ThroughTheRealHandler(string actionType)
    {
        var model = ExampleAction(actionType);
        var action = new DeploymentActionDto { Name = model.Name, ActionType = model.ActionType, Properties = model.Properties.Select(p => new DeploymentActionPropertyDto { PropertyName = p.PropertyName, PropertyValue = p.PropertyValue }).ToList() };
        var handler = RealHandler(actionType);

        handler.CanHandle(action).ShouldBeTrue();

        var intent = await handler.DescribeIntentAsync(DeployContext(action), CancellationToken.None);

        intent.ShouldNotBeNull();
        intent.Name.ShouldNotBeNullOrWhiteSpace();
    }

    public static TheoryData<string> SupportedTypes()
    {
        var data = new TheoryData<string>();

        foreach (var spec in ActionTypeCatalog.Specs.Where(s => s.Status == ActionTypeStatus.Supported)) data.Add(spec.Type);

        return data;
    }

    // ── Aliases ─────────────────────────────────────────────────────────────

    [Fact]
    public void EveryAliasConstant_IsDeclaredByExactlyOneSpec_AndNamesNoType()
    {
        var constants = typeof(SpecialVariables.ActionTypeAliases).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()).ToList();
        var declared = ActionTypeCatalog.Specs.SelectMany(s => s.Aliases ?? []).ToList();

        declared.ShouldBe(constants, ignoreOrder: true);
        declared.ShouldAllBe(a => ActionTypeCatalog.Registry.Find(a) == null);
        declared.ShouldAllBe(a => ActionTypeCatalog.Registry.FindByAlias(a).Status == ActionTypeStatus.Supported);
        ActionTypeCatalog.Registry.FindByAlias(SpecialVariables.ActionTypes.Script).ShouldBeNull();
        ActionTypeCatalog.Registry.FindByAlias(null).ShouldBeNull();
    }

    // ── Steps Squid writes itself ───────────────────────────────────────────

    [Fact]
    public async Task EveryRecipesPlan_PassesTheValidator_AsAnAiAgentsStep()
    {
        var plans = new[]
        {
            await new DockerfileRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Of(RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080"))), CancellationToken.None),
            await new StaticSiteRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Of(RecipeFacts.Static(), RecipeFacts.StaticDir("."))), CancellationToken.None)
        };

        foreach (var action in plans.SelectMany(p => p.Steps).SelectMany(s => s.Actions))
            ActionSpecChecks.For(aiAgent: true).AgentErrors(new object(), [AsApplied(action)], "Step.Actions").ShouldBeEmpty(action.Name);
    }

    // What DeploymentPlanApplier saves for a plan action: its properties, plus the built-in feed and package id when it deploys the package.
    private static CreateOrUpdateDeploymentActionModel AsApplied(PlanAction action)
    {
        var properties = action.Properties.Select(p => new ActionPropertyModel { PropertyName = p.Key, PropertyValue = p.Value }).ToList();

        if (action.Package != null) properties.AddRange([new ActionPropertyModel { PropertyName = SpecialVariables.Action.PackageFeedId, PropertyValue = "1" }, new ActionPropertyModel { PropertyName = SpecialVariables.Action.PackageId, PropertyValue = action.Package.PackageId }]);

        return new CreateOrUpdateDeploymentActionModel { Name = action.Name, ActionType = action.ActionType, Properties = properties };
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static CreateOrUpdateDeploymentActionModel ExampleAction(string actionType) => new()
    {
        Name = "example",
        ActionType = actionType,
        Properties = ActionTypeCatalog.Spec(actionType).Example.Select(e => new ActionPropertyModel { PropertyName = e.Key, PropertyValue = e.Value }).ToList()
    };

    // What a deployment supplies around the step: the release's version of the package the action names, and the environment and project names.
    private static ActionExecutionContext DeployContext(DeploymentActionDto action)
    {
        var packageId = action.GetProperty(SpecialVariables.Action.PackageId);
        var selected = packageId == null ? new List<SelectedPackageDto>() : [new SelectedPackageDto { ActionName = action.Name, PackageReferenceName = packageId, Version = "1.0.0" }];
        var variables = new List<VariableDto> { new() { Name = "Squid.Environment.Name", Value = "Production" }, new() { Name = "Squid.Project.Name", Value = "Shop" } };

        return new ActionExecutionContext { Step = new DeploymentStepDto { Name = "example" }, Action = action, Variables = variables, SelectedPackages = selected };
    }

    // The containers handler needs its YAML generator; every other handler describes its intent with no dependency set.
    private static IActionHandler RealHandler(string actionType)
    {
        if (actionType == SpecialVariables.ActionTypes.KubernetesDeployContainers) return new KubernetesYamlActionHandler([new KubernetesContainersActionYamlGenerator()]);

        return ActionTypeCatalog.Handlers().Single(h => h.ActionType == actionType);
    }

    private static async Task<bool> HelmFlagAsync(string key, string value)
    {
        var action = ExampleAction(SpecialVariables.ActionTypes.HelmChartUpgrade);

        if (value != null) action.Properties.Add(new ActionPropertyModel { PropertyName = key, PropertyValue = value });

        var dto = new DeploymentActionDto { Name = "helm", ActionType = action.ActionType, Properties = action.Properties.Select(p => new DeploymentActionPropertyDto { PropertyName = p.PropertyName, PropertyValue = p.PropertyValue }).ToList() };
        var intent = (HelmUpgradeIntent)await ((IActionHandler)new HelmUpgradeActionHandler()).DescribeIntentAsync(new ActionExecutionContext { Step = new DeploymentStepDto { Name = "helm" }, Action = dto, Variables = new List<VariableDto>() }, CancellationToken.None);

        return key switch
        {
            "Squid.Action.Helm.ResetValues" => intent.ResetValues,
            "Squid.Action.Helm.Wait" => intent.Wait,
            _ => intent.WaitForJobs
        };
    }

    private static DeploymentActionDto ContainersAction(params (string Key, string Value)[] properties) => new() { Name = "containers", ActionType = SpecialVariables.ActionTypes.KubernetesDeployContainers, Properties = properties.Select(p => new DeploymentActionPropertyDto { PropertyName = p.Key, PropertyValue = p.Value }).ToList() };

    private static IReadOnlyCollection<string> ContainersFiles(params (string Key, string Value)[] extra) => GenerateContainers(extra).Keys.ToList();

    private static string DeploymentYaml(params (string Key, string Value)[] extra) => Encoding.UTF8.GetString(GenerateContainers(extra)["deployment.yaml"]);

    private static Dictionary<string, byte[]> GenerateContainers((string Key, string Value)[] extra)
    {
        var example = ActionTypeCatalog.Spec(SpecialVariables.ActionTypes.KubernetesDeployContainers).Example.Select(e => (e.Key, e.Value)).Concat(extra);
        var action = new DeploymentActionDto { Name = "containers", ActionType = SpecialVariables.ActionTypes.KubernetesDeployContainers, Properties = example.Select(p => new DeploymentActionPropertyDto { PropertyName = p.Key, PropertyValue = p.Value }).ToList() };

        return new KubernetesContainersActionYamlGenerator().GenerateAsync(new DeploymentStepDto { Name = "containers" }, action, CancellationToken.None).GetAwaiter().GetResult();
    }
}
