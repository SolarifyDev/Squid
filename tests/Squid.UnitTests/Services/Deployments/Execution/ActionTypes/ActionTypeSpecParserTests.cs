using System.IO;
using System.Linq;
using System.Reflection;
using Squid.Calamari.Commands.Configuration;
using Squid.Calamari.Commands.StructuredConfig;
using Squid.Calamari.Commands.Substitution;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.OpenClaw;
using Squid.Core.Services.DeploymentExecution.Tentacle.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// The spec's defaults and allowed values are the backend's: each one the handler's own parser recognises, so a value an agent copies
/// from the spec never falls through to a parser's silent fallback. Keys read off the server (Calamari, the embedded scripts) are checked
/// against those readers too.
/// </summary>
public class ActionTypeSpecParserTests
{
    [Theory]
    [InlineData("Squid.Script")]
    [InlineData("Squid.KubernetesDeployRawYaml")]
    [InlineData("Squid.KubernetesKustomize")]
    [InlineData("Squid.HelmChartUpgrade")]
    public void ScriptSyntax_EveryAllowedValueAndTheDefault_ParseToThemselves(string actionType)
    {
        var syntax = ActionTypeCatalog.Property(actionType, SpecialVariables.Action.ScriptSyntax);

        foreach (var value in syntax.AllowedValues.Select(v => v.Value))
            ScriptSyntaxHelper.ResolveSyntax(Action((SpecialVariables.Action.ScriptSyntax, value))).ToString().ShouldBe(value);

        ScriptSyntaxHelper.ResolveSyntax(Action()).ToString().ShouldBe(syntax.Default);
    }

    [Fact]
    public void HealthCheck_EveryAllowedValue_IsRecognised_AndTheDefaultIsWhatUnsetMeans()
    {
        var unset = HealthCheckActionHandler.ParseSettings(Action());

        foreach (var key in new[] { SpecialVariables.Action.HealthCheckType, SpecialVariables.Action.HealthCheckErrorHandling, SpecialVariables.Action.HealthCheckIncludeMachinesInDeployment })
        {
            var property = ActionTypeCatalog.Property(SpecialVariables.ActionTypes.HealthCheck, key);
            var parsed = property.AllowedValues.Select(v => HealthCheckActionHandler.ParseSettings(Action((key, v.Value)))).ToList();

            parsed.Distinct().Count().ShouldBe(property.AllowedValues.Count, $"{key}: every allowed value must select a different setting");
            HealthCheckActionHandler.ParseSettings(Action((key, property.Default))).ShouldBe(unset, $"{key}: the default must be what an unset key means");
        }
    }

    [Fact]
    public void KubernetesApplyFlags_TrueTurnsThemOn_AndTheDefaultsAreWhatUnsetMeans()
    {
        KubernetesApplyIntentFactory.ReadServerSideApply(Action((KubernetesProperties.ServerSideApplyEnabled, ActionPropertySpecs.True), (KubernetesProperties.ServerSideApplyForceConflicts, ActionPropertySpecs.True))).ShouldBe((true, KubernetesActionTypeSpecs.FieldManager.Default, true));
        KubernetesApplyIntentFactory.ReadServerSideApply(Action()).ShouldBe((false, KubernetesActionTypeSpecs.FieldManager.Default, false));
        KubernetesApplyIntentFactory.ReadObjectStatusCheck(Action((KubernetesProperties.ObjectStatusCheck, ActionPropertySpecs.True))).ShouldBe((true, int.Parse(KubernetesActionTypeSpecs.ObjectStatusCheckTimeout.Default)));
        KubernetesApplyIntentFactory.ReadObjectStatusCheck(Action()).ObjectStatusCheck.ShouldBeFalse();
        KubernetesApplyIntentFactory.ReadWaitForJobs(Action()).ShouldBe(bool.Parse(KubernetesActionTypeSpecs.WaitForJobs.Default));
        KubernetesApplyIntentFactory.ReadWaitForJobs(Action((KubernetesProperties.WaitForJobs, ActionPropertySpecs.False))).ShouldBeFalse();
    }

    [Fact]
    public void OpenClawAssert_EveryAllowedOperator_IsItsOwnSwitchArm_NotTheEqualsFallback()
    {
        // Each row passes under its operator and fails under plain "equals" (the fallback for an unknown operator).
        var discriminating = new Dictionary<string, (string Actual, string Expected)>
        {
            ["equalsignorecase"] = ("OK", "ok"),
            ["contains"] = ("all good", "good"),
            ["matches"] = ("v1.2.3", "^v\\d"),
            ["notequals"] = ("a", "b"),
            ["greaterthan"] = ("5", "3"),
            ["lessthan"] = ("3", "5")
        };

        var operators = ActionTypeCatalog.Property(SpecialVariables.ActionTypes.OpenClawAssert, SpecialVariables.OpenClaw.PropOperator).AllowedValues.Select(v => v.Value).ToList();

        operators.ShouldBe(["equals", .. discriminating.Keys], ignoreOrder: true);
        OpenClawExecutionStrategy.EvaluateAssertion("x", "equals", "x").ShouldBeTrue();

        foreach (var (op, (actual, expected)) in discriminating)
        {
            OpenClawExecutionStrategy.EvaluateAssertion(actual, op, expected).ShouldBeTrue(op);
            OpenClawExecutionStrategy.EvaluateAssertion(actual, "equals", expected).ShouldBeFalse(op);
        }
    }

    [Theory]
    [InlineData("Squid.Action.WindowsService.ServiceAccount")]
    [InlineData("Squid.Action.WindowsService.StartMode")]
    [InlineData("Squid.Action.WindowsService.DesiredStatus")]
    public void WindowsService_EveryAllowedValue_IsASwitchArmOfTheScript(string key)
    {
        var script = EmbeddedScript("DeployWindowsService.ps1");
        var property = ActionTypeCatalog.Property(SpecialVariables.ActionTypes.DeployWindowsService, key);

        foreach (var value in property.AllowedValues.Select(v => v.Value))
            script.ShouldContain($"'{value.ToLowerInvariant()}' {{", customMessage: $"{key}={value} is not accepted by DeployWindowsService.ps1");

        script.ShouldContain($"Get-SquidParameter '{key}' '{property.Default}'");
    }

    [Fact]
    public void Iis_EveryIdentityType_IsAcceptedByTheScript_AndMergeIsTheOnlyNonDefaultBindingMode()
    {
        var script = EmbeddedScript("DeployToIISWebSite.ps1");
        var identity = ActionTypeCatalog.Property(SpecialVariables.ActionTypes.DeployToIISWebSite, IISDeployProperties.ApplicationPoolIdentityType);

        script.ShouldContain($"Expected one of: {string.Join(", ", identity.AllowedValues.Select(v => v.Value))}.");
        script.ShouldContain("if($existingBindings -eq \"Merge\")");
    }

    [Fact]
    public void ScriptBuilders_PassEveryDeclaredKey_AndTheSpecDeclaresEveryKeyTheyPass()
    {
        ActionTypeCatalog.Spec(SpecialVariables.ActionTypes.DeployToIISWebSite).Properties.Select(p => p.Key).ShouldBe(IISDeployScriptBuilder.RecognisedProperties, ignoreOrder: true);

        var windowsServiceKeys = ActionTypeCatalog.Spec(SpecialVariables.ActionTypes.DeployWindowsService).Properties.Select(p => p.Key).Except([SpecialVariables.Action.PackageFeedId, SpecialVariables.Action.PackageId]);

        windowsServiceKeys.ShouldBe(WindowsServiceDeployScriptBuilder.RecognisedProperties, ignoreOrder: true);
    }

    [Fact]
    public void DeployPackage_DeclaresEveryKeyCalamariReads_AsAKeyOrAnAlias()
    {
        var spec = ActionTypeCatalog.Spec(SpecialVariables.ActionTypes.TentaclePackage);
        var declared = spec.Properties.SelectMany(p => (p.Aliases ?? []).Prepend(p.Key)).ToHashSet();
        var calamariTypes = new[] { typeof(ConfigurationVariablesVariableNames), typeof(ConfigurationTransformsVariableNames), typeof(SubstituteInFilesVariableNames), typeof(StructuredConfigVariableNames), typeof(ConfigurationVariablesVariableNames).Assembly.GetType("Squid.Calamari.Commands.Package.PackageInstallOptionProperties", throwOnError: true) };

        foreach (var key in calamariTypes.SelectMany(ConstantStrings))
            declared.ShouldContain(key, $"Calamari reads {key} for a package deploy but the TentaclePackage spec does not declare it");
    }

    private static IEnumerable<string> ConstantStrings(Type type)
    {
        var own = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue());

        return own.Concat(type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(ConstantStrings));
    }

    private static string EmbeddedScript(string fileName)
    {
        var assembly = typeof(IISDeployScriptBuilder).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(fileName, StringComparison.Ordinal));

        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);

        return reader.ReadToEnd();
    }

    private static DeploymentActionDto Action(params (string Key, string Value)[] properties) => new()
    {
        Name = "action",
        Properties = properties.Select(p => new DeploymentActionPropertyDto { PropertyName = p.Key, PropertyValue = p.Value }).ToList()
    };
}
