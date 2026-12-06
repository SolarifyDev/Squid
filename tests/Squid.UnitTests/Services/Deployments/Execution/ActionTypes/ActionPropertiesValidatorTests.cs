using System.Linq;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// The spec validator, one rule at a time, over the real catalog: what it reports for a type, a key, a value and a missing key, the field
/// each issue names and the nearest valid name it suggests. Whether an issue refuses or warns is the caller's (DeploymentActionSpecCheckTests).
/// </summary>
public class ActionPropertiesValidatorTests
{
    private const string Script = SpecialVariables.ActionTypes.Script;
    private const string Package = SpecialVariables.ActionTypes.TentaclePackage;
    private const string Containers = SpecialVariables.ActionTypes.KubernetesDeployContainers;

    // ── Type ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Squid.Scirpt", "Squid.Script")]
    [InlineData("Squid.HelmChartUpgrad", "Squid.HelmChartUpgrade")]
    [InlineData("Squid.AzurePowerShell", null)]
    [InlineData("Squid.AwsRunScript", null)]
    [InlineData("Squid.AzureAppService", null)]
    public void UnknownType_IsAnActionTypeIssue_NamingTheNearestSupportedType(string actionType, string nearest)
    {
        var issue = Validate(actionType).ShouldHaveSingleItem();

        issue.Field.ShouldBe("ActionType");
        issue.Key.ShouldBeNull();
        issue.Message.ShouldStartWith($"Unknown action type '{actionType}'.");
        if (nearest != null) issue.Message.ShouldBe($"Unknown action type '{actionType}'. Did you mean '{nearest}'?");
    }

    [Theory]
    [InlineData("Totally.Unrelated")]
    [InlineData("x")]
    public void FarFromEveryName_GetsNoSuggestion(string name)
    {
        Validate(name).ShouldHaveSingleItem().Message.ShouldBe($"Unknown action type '{name}'.");
        Validate(Script, (SpecialVariables.Action.ScriptBody, "echo"), ($"Squid.Action.{name}", "x")).ShouldHaveSingleItem().Message.ShouldBe($"Squid.Script does not read 'Squid.Action.{name}'.");
    }

    [Theory]
    [InlineData(SpecialVariables.ActionTypes.HttpRequest)]
    [InlineData(SpecialVariables.ActionTypes.DeployRelease)]
    [InlineData(SpecialVariables.ActionTypes.DeployIngress)]
    public void ReservedType_IsAnActionTypeIssue_AndItsPropertiesAreNotChecked(string actionType)
    {
        var issue = Validate(actionType, ("Squid.Action.Whatever", "x")).ShouldHaveSingleItem();

        issue.Field.ShouldBe("ActionType");
        issue.Message.ShouldContain("reserved");
    }

    [Theory]
    [InlineData(SpecialVariables.ActionTypeAliases.ManualIntervention, SpecialVariables.ActionTypes.Manual)]
    [InlineData(SpecialVariables.ActionTypeAliases.IIS, SpecialVariables.ActionTypes.DeployToIISWebSite)]
    [InlineData(SpecialVariables.ActionTypeAliases.WindowsService, SpecialVariables.ActionTypes.DeployWindowsService)]
    [InlineData(SpecialVariables.ActionTypeAliases.KubernetesKustomize, SpecialVariables.ActionTypes.KubernetesKustomize)]
    public void Alias_IsAnActionTypeIssue_NamingTheCanonicalType_AndCanonicalTypeMapsIt(string alias, string canonical)
    {
        var example = ActionTypeCatalog.Spec(canonical).Example.Select(e => (e.Key, e.Value)).ToArray();

        Validate(alias, example).ShouldHaveSingleItem().Message.ShouldBe($"'{alias}' is another name for '{canonical}'; send '{canonical}'.");
        ActionSpecChecks.Validator.CanonicalType(alias).ShouldBe(canonical);
        ActionSpecChecks.Validator.CanonicalType(alias.ToLowerInvariant()).ShouldBe(canonical);
    }

    [Theory]
    [InlineData(Script)]
    [InlineData("squid.script")]
    [InlineData("Squid.Unknown")]
    [InlineData(null)]
    public void CanonicalType_LeavesEveryNameThatIsNotAnAlias_AsItIs(string actionType)
    {
        ActionSpecChecks.Validator.CanonicalType(actionType).ShouldBe(actionType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyType_IsLeftToTheMessageValidation(string actionType)
    {
        Validate(actionType, ("Squid.Action.Anything", "x")).ShouldBeEmpty();
    }

    [Fact]
    public void TypeInAnotherCase_IsTheSameType_AsTheHandlerRegistryResolvesIt()
    {
        Validate("squid.script", (SpecialVariables.Action.ScriptBody, "echo hi")).ShouldBeEmpty();
    }

    // ── Keys ────────────────────────────────────────────────────────────────

    // A step property sent among an action's properties is read by nothing there: the issue says where it goes instead of calling it unknown.
    [Theory]
    [InlineData(SpecialVariables.Step.TargetRoles)]
    [InlineData(SpecialVariables.Step.RunOnServer)]
    [InlineData(SpecialVariables.Step.MaxParallelism)]
    public void AStepPropertyAmongTheActionsProperties_IsNamedAsAStepProperty(string key)
    {
        var issue = Validate(Script, (SpecialVariables.Action.ScriptBody, "echo"), (key, "web")).ShouldHaveSingleItem();

        issue.Field.ShouldBe("Properties[1].PropertyName");
        issue.Key.ShouldBe(key);
        issue.Message.ShouldBe($"{key} is a step property: put it in the step's properties, not the action's.");
    }

    [Theory]
    [InlineData("Squid.Action.Script.Sytnax", "Squid.Action.Script.Syntax")]
    [InlineData("Squid.Action.script.syntax", "Squid.Action.Script.Syntax")]
    [InlineData("Squid.Action.Script.ScriptBdy", "Squid.Action.Script.ScriptBody")]
    public void UnknownKey_IsAPropertyNameIssue_NamingTheNearestDeclaredKey(string key, string nearest)
    {
        var issue = Validate(Script, (SpecialVariables.Action.ScriptBody, "echo hi"), (key, "Bash")).ShouldHaveSingleItem();

        issue.Field.ShouldBe("Properties[1].PropertyName");
        issue.Key.ShouldBe(key);
        issue.Message.ShouldBe($"Squid.Script does not read '{key}'. Did you mean '{nearest}'?");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void PropertyWithoutAName_IsAPropertyNameIssue(string key)
    {
        Validate(Script, (SpecialVariables.Action.ScriptBody, "echo hi"), (key, "x")).ShouldHaveSingleItem().Field.ShouldBe("Properties[1].PropertyName");
    }

    [Fact]
    public void LegacyAliasOfAKey_IsAccepted_AndItsValueIsChecked()
    {
        const string legacy = "Squid.Action.IISWebSite.ConfigurationVariables.Enabled";

        Validate(Package, (SpecialVariables.Action.PackageFeedId, "1"), (SpecialVariables.Action.PackageId, "app"), (legacy, "True")).ShouldBeEmpty();
        Validate(Package, (SpecialVariables.Action.PackageFeedId, "1"), (SpecialVariables.Action.PackageId, "app"), (legacy, "yes")).ShouldHaveSingleItem().Field.ShouldBe("Properties[2].PropertyValue");
    }

    [Fact]
    public void UiKeysNothingReads_AreUnknown()
    {
        var issues = Validate(Containers, ("Squid.Action.KubernetesContainers.ObjectStatusCheckWaitForJobs", "True"), ("Squid.Action.EnabledFeatures", "Squid.Features.CustomScripts"));

        issues.Select(i => i.Field).ShouldBe(["Properties[0].PropertyName", "Properties[1].PropertyName"]);
        issues[0].Message.ShouldContain("does not read 'Squid.Action.KubernetesContainers.ObjectStatusCheckWaitForJobs'. Did you mean");
    }

    // ── Values ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("enabled")]
    [InlineData("legacyWait")]
    [InlineData("disabled")]
    [InlineData("true")]
    [InlineData("1")]
    public void Bool_AcceptsOnlyTheDeclaredSpelling_SoTheUiStatusCheckValuesAreIssues(string value)
    {
        var issue = Validate(Containers, ("Squid.Action.KubernetesContainers.ObjectStatusCheck", value)).ShouldHaveSingleItem();

        issue.Field.ShouldBe("Properties[0].PropertyValue");
        issue.Message.ShouldBe($"Squid.Action.KubernetesContainers.ObjectStatusCheck takes True or False, not '{value}'.");
    }

    [Theory]
    [InlineData("True")]
    [InlineData("False")]
    public void Bool_TheDeclaredSpellings_AreAccepted(string value)
    {
        Validate(Containers, ("Squid.Action.KubernetesContainers.ObjectStatusCheck", value)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("bash", false)]
    [InlineData("Ruby", false)]
    [InlineData("Bash", true)]
    [InlineData("Python", true)]
    public void Enum_AcceptsOnlyTheDeclaredValues_InTheirSpelling(string value, bool accepted)
    {
        var issues = Validate(Script, (SpecialVariables.Action.ScriptBody, "echo hi"), (SpecialVariables.Action.ScriptSyntax, value));

        issues.Count.ShouldBe(accepted ? 0 : 1);
        if (!accepted) issues[0].Message.ShouldBe($"Squid.Action.Script.Syntax takes one of Bash, PowerShell, Python, not '{value}'.");
    }

    [Theory]
    [InlineData("3", true)]
    [InlineData("-1", true)]
    [InlineData("three", false)]
    [InlineData("1.5", false)]
    public void Int_MustParseAsAWholeNumber(string value, bool accepted)
    {
        Validate(Containers, ("Squid.Action.KubernetesContainers.Replicas", value)).Count.ShouldBe(accepted ? 0 : 1);
    }

    [Theory]
    [InlineData("[{\"Name\":\"web\",\"Image\":\"nginx\"}]", true)]
    [InlineData("[{\"Name\":", false)]
    [InlineData("not json", false)]
    public void Json_MustParse(string value, bool accepted)
    {
        Validate(Containers, ("Squid.Action.KubernetesContainers.Containers", value)).Count.ShouldBe(accepted ? 0 : 1);
    }

    [Theory]
    [InlineData("apiVersion: v1\nkind: ConfigMap\n---\nkind: Secret\n", true)]
    [InlineData("a: [1, 2", false)]
    [InlineData("key: : value", false)]
    public void Yaml_MustParse(string value, bool accepted)
    {
        Validate(SpecialVariables.ActionTypes.KubernetesDeployRawYaml, ("Squid.Action.KubernetesYaml.InlineYaml", value)).Count.ShouldBe(accepted ? 0 : 1);
    }

    [Theory]
    [InlineData("Squid.Action.KubernetesContainers.Replicas", "#{Replicas}")]
    [InlineData("Squid.Action.KubernetesContainers.ObjectStatusCheck", "#{StatusCheck}")]
    [InlineData("Squid.Action.KubernetesContainers.DeploymentStyle", "#{Style}")]
    [InlineData("Squid.Action.KubernetesContainers.Containers", "[{\"Name\": #{Name}}]")]
    [InlineData("Squid.Action.KubernetesContainers.Replicas", "")]
    [InlineData("Squid.Action.KubernetesContainers.Replicas", "  ")]
    public void VariableOrEmptyValues_AreTakenAsValid(string key, string value)
    {
        Validate(Containers, (key, value)).ShouldBeEmpty();
    }

    // ── Parse caps ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Squid.Action.KubernetesYaml.InlineYaml", SpecialVariables.ActionTypes.KubernetesDeployRawYaml)]
    [InlineData("Squid.Action.KubernetesContainers.Containers", Containers)]
    public void DeeplyNestedValue_IsRefusedQuickly_WithoutAFullParse(string key, string actionType)
    {
        var nested = new string('[', 50_000) + new string(']', 50_000);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var issue = Validate(actionType, (key, nested)).ShouldHaveSingleItem();

        watch.ElapsedMilliseconds.ShouldBeLessThan(1000, "a 100 KB nested value must not hold up a save");
        issue.Message.ShouldBe($"{key} is nested more than 64 levels deep; flatten it.");
        issue.Advisory.ShouldBeFalse();
    }

    [Theory]
    [InlineData(64, false)]
    [InlineData(65, true)]
    public void YamlNesting_IsRefusedOnlyPastTheCap(int depth, bool refused)
    {
        var value = string.Concat(Enumerable.Repeat("{a: ", depth)) + "1" + new string('}', depth);

        Validate(SpecialVariables.ActionTypes.KubernetesDeployRawYaml, ("Squid.Action.KubernetesYaml.InlineYaml", value)).Count.ShouldBe(refused ? 1 : 0);
    }

    [Fact]
    public void BlockNestedYaml_PastTheCap_IsRefused()
    {
        var value = string.Concat(Enumerable.Range(0, 70).Select(i => new string(' ', i * 2) + "a:\n")) + new string(' ', 140) + "b";

        Validate(SpecialVariables.ActionTypes.KubernetesDeployRawYaml, ("Squid.Action.KubernetesYaml.InlineYaml", value)).ShouldHaveSingleItem().Message.ShouldContain("nested more than 64 levels");
    }

    [Theory]
    [InlineData("Squid.Action.KubernetesYaml.InlineYaml", SpecialVariables.ActionTypes.KubernetesDeployRawYaml)]
    [InlineData("Squid.Action.KubernetesContainers.Containers", Containers)]
    public void ValueLargerThanTheCap_IsNotParsed_AndOnlyAdvised(string key, string actionType)
    {
        var huge = "[" + new string(' ', 256 * 1024) + "not valid";

        var issue = Validate(actionType, (key, huge)).ShouldHaveSingleItem();

        issue.Advisory.ShouldBeTrue();
        issue.Message.ShouldBe($"{key} is larger than 256 KB, so it was not checked.");
    }

    // ── Case of bool and enum values ────────────────────────────────────────

    [Theory]
    [InlineData("Squid.Action.KubernetesContainers.ObjectStatusCheck", "true", "True")]
    [InlineData("Squid.Action.KubernetesContainers.ObjectStatusCheck", "FALSE", "False")]
    [InlineData("Squid.Action.KubernetesContainers.DeploymentStyle", "recreate", "Recreate")]
    [InlineData("Squid.Action.KubernetesContainers.DeploymentResourceType", "STATEFULSET", "StatefulSet")]
    public void ValueInAnotherCase_IsAcceptedIgnoringCase_AndRewrittenToTheDeclaredSpelling(string key, string value, string declared)
    {
        Validate(Containers, (key, value)).Count.ShouldBe(1, "spelled exactly, only the declared spelling is accepted");
        ValidateIgnoringCase(Containers, (key, value)).ShouldBeEmpty();

        var properties = ActionSpecChecks.Properties((key, value), ("Squid.Action.KubernetesContainers.Replicas", "true"), ("Squid.Action.KubernetesContainers.PodHostNetworking", "#{hostnet}"));

        ActionSpecChecks.Validator.CanonicalizeValueSpelling(Containers, properties);

        properties.Select(p => p.PropertyValue).ShouldBe([declared, "true", "#{hostnet}"], "only bool and enum values are rewritten, never a variable");
    }

    [Fact]
    public void CanonicalizeValueSpelling_LeavesUnknownTypesKeysAndValues()
    {
        var properties = ActionSpecChecks.Properties(("Squid.Action.Unknown", "true"), ("Squid.Action.KubernetesContainers.ObjectStatusCheck", "enabled"));

        ActionSpecChecks.Validator.CanonicalizeValueSpelling(Containers, properties);
        ActionSpecChecks.Validator.CanonicalizeValueSpelling("Squid.Nope", properties);

        properties.Select(p => p.PropertyValue).ShouldBe(["true", "enabled"]);
    }

    // ── Required keys ───────────────────────────────────────────────────────

    [Fact]
    public void MissingRequiredKey_IsAPropertiesIssue_NamingTheKey()
    {
        var issues = Validate(Package, (SpecialVariables.Action.PackageId, "app"));

        var issue = issues.ShouldHaveSingleItem();
        issue.Field.ShouldBe("Properties");
        issue.Key.ShouldBe(SpecialVariables.Action.PackageFeedId);
        issue.Message.ShouldBe("Squid.TentaclePackage needs Squid.Action.Package.FeedId.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void RequiredKeyWithAnEmptyValue_IsMissing(string value)
    {
        Validate(Script, (SpecialVariables.Action.ScriptBody, value)).ShouldHaveSingleItem().Key.ShouldBe(SpecialVariables.Action.ScriptBody);
    }

    [Theory]
    [InlineData("Custom", true)]
    [InlineData("custom", true)]
    [InlineData("Versioned", false)]
    [InlineData("#{Mode}", false)]
    [InlineData(null, false)]
    public void ConditionallyRequiredKey_IsRequiredOnlyWhenItsConditionHolds(string mode, bool required)
    {
        var properties = new List<(string, string)> { (SpecialVariables.Action.PackageFeedId, "1"), (SpecialVariables.Action.PackageId, "app") };

        if (mode != null) properties.Add((SpecialVariables.Action.InstallationDirectoryMode, mode));

        var missing = Validate(Package, properties.ToArray()).Where(i => i.Field == "Properties").ToList();

        missing.Count.ShouldBe(required ? 1 : 0);
        if (required) missing[0].Message.ShouldBe("Squid.Action.Package.CustomInstallationDirectory is needed when Squid.Action.Package.InstallationDirectoryMode is Custom.");
    }

    [Fact]
    public void ConditionallyRequiredKey_UsesTheConditionKeysDefault_WhenItIsUnset()
    {
        // WindowsService.CreateOrUpdateService defaults to True, so the service name is needed unless it is turned off.
        var feed = (SpecialVariables.Action.PackageFeedId, "1");
        var package = (SpecialVariables.Action.PackageId, "svc");

        Validate(SpecialVariables.ActionTypes.DeployWindowsService, feed, package).Select(i => i.Key).ShouldBe(["Squid.Action.WindowsService.ServiceName", "Squid.Action.WindowsService.ExecutablePath"], ignoreOrder: true);
        Validate(SpecialVariables.ActionTypes.DeployWindowsService, feed, package, ("Squid.Action.WindowsService.CreateOrUpdateService", "False")).ShouldBeEmpty();
    }

    [Fact]
    public void EveryIssueOfAnAction_IsReported_InPropertyOrderThenMissingKeys()
    {
        var issues = Validate(Package, ("Squid.Action.Package.FeedIdd", "1"), (SpecialVariables.Action.PackageRetentionCount, "many"));

        issues.Select(i => i.Field).ShouldBe(["Properties[0].PropertyName", "Properties[1].PropertyValue", "Properties", "Properties"]);
    }

    // A warning is answered, logged and stored: an issue about a secret's value names the key and what it takes, never the value.
    [Fact]
    public void AnIssueAboutASecretsValue_NeverQuotesIt()
    {
        var issue = Validate(SpecialVariables.ActionTypes.KubernetesDeploySecret, ("Squid.Action.KubernetesContainers.SecretName", "app"), ("Squid.Action.KubernetesContainers.SecretValues", "not-json-s3cret")).ShouldHaveSingleItem();

        issue.Field.ShouldBe("Properties[1].PropertyValue");
        issue.Message.ShouldBe("Squid.Action.KubernetesContainers.SecretValues takes valid JSON.");
        issue.Message.ShouldNotContain("s3cret");
    }

    private static List<ActionPropertyIssue> Validate(string actionType, params (string Key, string Value)[] properties) => ActionSpecChecks.Validator.Validate(actionType, ActionSpecChecks.Properties(properties), ignoreValueCase: false).ToList();

    private static List<ActionPropertyIssue> ValidateIgnoringCase(string actionType, params (string Key, string Value)[] properties) => ActionSpecChecks.Validator.Validate(actionType, ActionSpecChecks.Properties(properties), ignoreValueCase: true).ToList();
}
