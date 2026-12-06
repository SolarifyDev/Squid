using System.Linq;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// The spec validator checks Json and Yaml values against their schemas: one issue per place, each naming a JSON pointer into the value; an AI
/// agent's step is refused on them, anyone else's saved with them as warnings; a secret value is never quoted.
/// </summary>
public class ActionPropertySchemaValidationTests
{
    private const string Containers = SpecialVariables.ActionTypes.KubernetesDeployContainers;
    private const string Helm = SpecialVariables.ActionTypes.HelmChartUpgrade;

    [Fact]
    public void AMalformedContainer_IsAnIssuePerPlace_OnThePropertyValue()
    {
        var issues = Validate(Containers, (KubernetesProperties.Containers, "[{\"Name\":\"web\",\"image\":\"nginx\",\"Ports\":[{\"key\":\"http\",\"value\":80}]}]"));

        issues.ShouldAllBe(i => i.Field == "Properties[0].PropertyValue" && i.Key == KubernetesProperties.Containers && !i.Advisory);
        issues.Select(i => i.Message).ShouldBe(
        [
            $"{KubernetesProperties.Containers} at /0/image: is not a key this object takes. Did you mean 'Image'?",
            $"{KubernetesProperties.Containers} at /0/Ports/0/value: expected a string, not an integer.",
            $"{KubernetesProperties.Containers} at /0: needs 'Image'."
        ], ignoreOrder: true);
    }

    [Fact]
    public void InvalidJson_IsStillOneIssue_AndTheSchemaIsNotChecked()
    {
        Validate(Containers, (KubernetesProperties.Containers, "[{")).ShouldHaveSingleItem().Message.ShouldStartWith($"{KubernetesProperties.Containers} takes valid JSON");
    }

    [Theory]
    [InlineData("[{\"Type\":\"ValuesFile\",\"Value\":\"values-staging.yaml\"}]", "at /0/Type: must be one of InlineYaml, KeyValues.")]
    [InlineData("[{\"type\":\"keyvalues\",\"value\":{\"a\":\"1\"}}]", "at /0/value: expected a string, not an object.")]
    [InlineData("{\"Type\":\"InlineYaml\"}", ": expected an array, not an object.")]
    public void HelmValueSources_AnUnknownTypeOrAnObjectValue_IsAnIssue_NotASilentSkip(string value, string expected)
    {
        Validate(Helm, (KubernetesHelmProperties.ValueSources, value)).Select(i => i.Message).ShouldContain($"{KubernetesHelmProperties.ValueSources} {expected}".Replace(" :", ":"));
    }

    [Fact]
    public void HelmValueSources_KnownTypesInAnyCase_Pass()
    {
        Validate(Helm, (KubernetesHelmProperties.ValueSources, "[{\"type\":\"inlineyaml\",\"value\":\"a: 1\"},{\"Type\":\"KeyValues\",\"Value\":\"{\\\"b\\\":\\\"2\\\"}\"}]")).ShouldBeEmpty();
    }

    [Fact]
    public void AYamlValueWhoseRootIsNotAMapping_IsAnIssue()
    {
        Validate(Helm, (KubernetesHelmProperties.YamlValues, "- a\n- b\n")).ShouldHaveSingleItem().Message.ShouldBe($"{KubernetesHelmProperties.YamlValues} at document 1: expected an object, not an array.");
    }

    [Theory]
    [InlineData("[{\"Name\":\"web\",\"Image\":\"#{Image}\",\"Ports\":[{\"key\":\"http\",\"value\":\"#{Port}\"}]}]")]
    [InlineData("#{ContainersJson}")]
    [InlineData("[{\"Name\":\"web\",\"Image\":\"nginx\",\"Ports\":#{Ports}}]")]
    public void Variables_AreTakenAsValid_WhereTheyStandForAString_OrTheValueCannotBeParsed(string value)
    {
        Validate(Containers, (KubernetesProperties.Containers, value)).ShouldBeEmpty();
    }

    [Fact]
    public void AVariableInsideParseableJson_DoesNotHideAWrongShape()
    {
        Validate(Containers, (KubernetesProperties.Containers, "[{\"Name\":\"#{Name}\",\"Ports\":[{\"key\":\"http\",\"value\":80}]}]")).Select(i => i.Message).ShouldContain($"{KubernetesProperties.Containers} at /0/Ports/0/value: expected a string, not an integer.");
    }

    [Fact]
    public void ASecretMap_IsChecked_WithoutQuotingItsValues()
    {
        var issues = Validate(SpecialVariables.ActionTypes.KubernetesDeploySecret, (KubernetesProperties.SecretName, "s"), (KubernetesProperties.SecretValues, "{\"password\":12345678,\"token\":\"hunter2\"}"));

        issues.ShouldHaveSingleItem().Message.ShouldBe($"{KubernetesProperties.SecretValues} at /password: expected a string, not an integer.");
        issues[0].Message.ShouldNotContain("12345678");
        issues[0].Message.ShouldNotContain("hunter2");
    }

    [Fact]
    public void AnOversizedValue_IsOnlyAnAdvisory_AndItsSchemaIsNotChecked()
    {
        var huge = "[" + string.Join(",", Enumerable.Repeat("{\"Name\":1}", 30_000)) + "]";

        Validate(Containers, (KubernetesProperties.Containers, huge)).ShouldHaveSingleItem().Advisory.ShouldBeTrue();
    }

    // ── Who calls: an agent is refused, anyone else warned ──────────────────

    private const string MalformedContainers = "[{\"Name\":\"web\",\"Image\":\"nginx\",\"Ports\":[{\"key\":\"http\",\"value\":80}]}]";

    [Fact]
    public void AnAgentsStep_IsRefused_NamingThePointerIntoTheValue()
    {
        var error = ActionSpecChecks.For(aiAgent: true).AgentErrors(new object(), [Action(MalformedContainers)], "Step.Actions").ShouldHaveSingleItem();

        error.Field.ShouldBe("Step.Actions[0].Properties[0].PropertyValue");
        error.Message.ShouldBe($"{KubernetesProperties.Containers} at /0/Ports/0/value: expected a string, not an integer.");
    }

    [Fact]
    public void AnyoneElsesStep_IsSaved_WithTheIssueAsAWarning()
    {
        var check = ActionSpecChecks.For(aiAgent: false);

        check.AgentErrors(new object(), [Action(MalformedContainers)], "Step.Actions").ShouldBeEmpty();
        check.PrepareForSave([Action(MalformedContainers)], "Step.Actions", agentCall: false).ShouldHaveSingleItem().Message.ShouldContain("/0/Ports/0/value");
    }

    [Fact]
    public async Task AnAgentSendingBackAPersonsStep_IsNotRefused_ForASchemaIssueItAlreadyHad()
    {
        var check = ActionSpecChecks.For(aiAgent: true, submitted: true, (7, Containers, [(KubernetesProperties.Containers, MalformedContainers)]));
        var resent = Action(MalformedContainers);

        resent.Id = 7;

        (await check.AgentErrorsAsync(1, [resent], "Step.Actions", CancellationToken.None)).ShouldBeEmpty();
    }

    // ── Tolerating what a stored step already had ───────────────────────────

    [Fact]
    public async Task AnAgentReorderingAStoredStepsContainers_IsNotRefused_ForIssuesTheyAlreadyHad()
    {
        var stored = "[" + string.Join(",", Enumerable.Range(1, 12).Select(i => $"{{\"Name\":\"c{i}\",\"Image\":\"nginx\",\"Ports\":[{{\"key\":\"http\",\"value\":80}}],\"Odd{i}\":1}}")) + "]";
        var reordered = "[" + string.Join(",", Enumerable.Range(1, 12).Reverse().Select(i => $"{{\"Name\":\"c{i}\",\"Image\":\"nginx\",\"Ports\":[{{\"key\":\"http\",\"value\":80}}],\"Odd{i}\":1}}")) + "]";
        var check = ActionSpecChecks.For(aiAgent: true, submitted: true, (7, Containers, [(KubernetesProperties.Containers, stored)]));
        var resent = Action(reordered);

        resent.Id = 7;

        (await check.AgentErrorsAsync(1, [resent], "Step.Actions", CancellationToken.None)).ShouldBeEmpty("24 stored issues, more than are shown, all tolerated whatever the order");
    }

    [Fact]
    public async Task AnAgentAddingAProblemToAStoredStep_IsRefused_ForThatProblemOnly()
    {
        const string stored = "[{\"Name\":\"web\",\"Image\":\"nginx\",\"Odd\":1}]";
        var check = ActionSpecChecks.For(aiAgent: true, submitted: true, (7, Containers, [(KubernetesProperties.Containers, stored)]));
        var resent = Action("[{\"Name\":\"web\",\"Image\":\"nginx\",\"Odd\":1,\"Ports\":[{\"key\":\"http\",\"value\":80}]}]");

        resent.Id = 7;

        (await check.AgentErrorsAsync(1, [resent], "Step.Actions", CancellationToken.None)).ShouldHaveSingleItem().Message.ShouldEndWith("/0/Ports/0/value: expected a string, not an integer.");
    }

    [Fact]
    public void AnIssuesIdentity_LeavesOutArrayIndices_ButNotKeys()
    {
        DeploymentActionSpecCheck.Identity(new() { Key = "k", Message = "k at /0/Ports/1/value: expected a string." }).ShouldBe(DeploymentActionSpecCheck.Identity(new() { Key = "k", Message = "k at /3/Ports/0/value: expected a string." }));
        DeploymentActionSpecCheck.Identity(new() { Key = "k", Message = "k at /0/Ports: x." }).ShouldNotBe(DeploymentActionSpecCheck.Identity(new() { Key = "k", Message = "k at /0/Args: x." }));
    }

    [Fact]
    public void AtMostTenIssues_AreAnsweredPerValue()
    {
        var containers = "[" + string.Join(",", Enumerable.Range(1, 30).Select(i => $"{{\"Name\":\"c{i}\",\"Image\":\"nginx\",\"Odd\":1}}")) + "]";

        ActionSpecChecks.For(aiAgent: true).AgentErrors(new object(), [Action(containers)], "Step.Actions").Count.ShouldBe(DeploymentActionSpecCheck.MaxIssuesPerValue);
        ActionSpecChecks.For(aiAgent: false).PrepareForSave([Action(containers)], "Step.Actions", agentCall: false).Count.ShouldBe(DeploymentActionSpecCheck.MaxIssuesPerValue);
    }

    // ── Image, IIS bindings ─────────────────────────────────────────────────

    [Theory]
    [InlineData("[{\"Name\":\"web\",\"Image\":\"\"}]", "at /0/Image: must not be empty.")]
    [InlineData("[{\"Name\":\"web\",\"Image\":\"\",\"PackageId\":\"\"}]", "at /0/Image: must not be empty.")]
    [InlineData("[{\"Name\":\"web\",\"Image\":\"\",\"PackageId\":\"acme/web\"}]", null)]
    [InlineData("[{\"Name\":\"web\",\"PackageId\":\"acme/web\"}]", null)]
    public void AContainer_NeedsANonEmptyImageOrPackageId(string containers, string expected)
    {
        var messages = Validate(Containers, (KubernetesProperties.Containers, containers)).Select(i => i.Message).ToList();

        if (expected == null) messages.ShouldBeEmpty();
        else messages.ShouldContain($"{KubernetesProperties.Containers} {expected}");
    }

    [Theory]
    [InlineData("[{\"enabled\":true,\"requireSni\":false,\"port\":80}]", null)]
    [InlineData("[{\"enabled\":false,\"port\":80}]", null)]
    [InlineData("[{\"Enabled\":\"False\",\"port\":80}]", null)]
    [InlineData("[{\"enabled\":true,\"port\":80}]", "at /0: needs 'requireSni'.")]
    [InlineData("[{\"enabled\":\"True\",\"port\":80}]", "at /0: needs 'requireSni'.")]
    [InlineData("[{\"requireSni\":false,\"port\":80}]", "at /0: needs 'enabled'.")]
    public void AnIisBinding_NeedsEnabled_AndRequireSniOnlyWhenEnabled(string bindings, string expected)
    {
        var messages = Validate(SpecialVariables.ActionTypes.DeployToIISWebSite, ("Squid.Action.IISWebSite.Bindings", bindings)).Where(i => i.Key == "Squid.Action.IISWebSite.Bindings").Select(i => i.Message).ToList();

        if (expected == null) messages.ShouldBeEmpty();
        else messages.ShouldContain($"Squid.Action.IISWebSite.Bindings {expected}");
    }

    private static CreateOrUpdateDeploymentActionModel Action(string containers) => new() { Name = "web", ActionType = Containers, Properties = ActionSpecChecks.Properties((KubernetesProperties.Containers, containers)) };

    private static IReadOnlyList<Squid.Message.Models.Deployments.ActionTypes.ActionPropertyIssue> Validate(string actionType, params (string Key, string Value)[] properties) => ActionSpecChecks.Validator.Validate(actionType, ActionSpecChecks.Properties(properties), ignoreValueCase: false).Where(i => i.Field != "Properties").ToList();
}
