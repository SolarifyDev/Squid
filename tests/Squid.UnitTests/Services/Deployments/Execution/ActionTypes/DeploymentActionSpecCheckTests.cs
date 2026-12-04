using System.Linq;
using Squid.Core.Validators.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// What a spec issue means to each caller (decisions 2 and 3): an AI agent's own step command is refused with a field error per issue it
/// introduces, named down to the property; anyone else's, and a step write a handler sends in turn (an import's), passes and is saved, its issues
/// answered as warnings, an alias type stored as the canonical one. An agent's bool and enum values are matched ignoring case and stored in the
/// declared spelling.
/// </summary>
public class DeploymentActionSpecCheckTests
{
    private const string Containers = SpecialVariables.ActionTypes.KubernetesDeployContainers;
    private const string StatusCheck = "Squid.Action.KubernetesContainers.ObjectStatusCheck";

    // ── An AI agent's create: refused, with precise field errors ────────────

    [Fact]
    public void AgentErrors_ForAnAiAgentsOwnCall_NameEachIssueDownToTheProperty()
    {
        var actions = new List<CreateOrUpdateDeploymentActionModel> { Valid(), Action(SpecialVariables.ActionTypes.Script, (SpecialVariables.Action.ScriptBody, "echo"), ("Squid.Action.Script.Sytnax", "Bash")) };

        var error = ActionSpecChecks.For(aiAgent: true).AgentErrors(new object(), actions, "Step.Actions").ShouldHaveSingleItem();

        error.Field.ShouldBe("Step.Actions[1].Properties[1].PropertyName");
        error.Message.ShouldContain("Did you mean 'Squid.Action.Script.Syntax'?");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AgentErrors_ForAnyoneElse_OrAMessageAHandlerSendsInTurn_AreNone(bool aiAgent, bool submitted)
    {
        var actions = new List<CreateOrUpdateDeploymentActionModel> { Action("Squid.AzurePowerShell", ("Squid.Action.Whatever", "x")) };

        ActionSpecChecks.For(aiAgent, submitted).AgentErrors(new object(), actions, "Step.Actions").ShouldBeEmpty();
    }

    [Fact]
    public void AgentErrors_ValueTooLargeToCheck_DoesNotRefuse()
    {
        var actions = new List<CreateOrUpdateDeploymentActionModel> { Action(SpecialVariables.ActionTypes.KubernetesDeployRawYaml, ("Squid.Action.KubernetesYaml.InlineYaml", "[" + new string(' ', 300 * 1024))) };

        ActionSpecChecks.For(aiAgent: true).AgentErrors(new object(), actions, "Step.Actions").ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void CreateValidator_RefusesOnlyAnAgentsOwnInvalidStep(bool aiAgent, bool submitted, bool valid)
    {
        var step = Step(Action(SpecialVariables.ActionTypeAliases.ManualIntervention), Action(SpecialVariables.ActionTypes.Script, ("Squid.Action.Script.Body", "echo")));

        var result = new CreateDeploymentStepCommandValidator(ActionSpecChecks.For(aiAgent, submitted)).Validate(new CreateDeploymentStepCommand { ProcessId = 1, Step = step });

        result.IsValid.ShouldBe(valid);
        if (!valid) result.Errors.Select(e => e.PropertyName).ShouldBe(["Step.Actions[0].ActionType", "Step.Actions[1].Properties[0].PropertyName", "Step.Actions[1].Properties"]);
    }

    [Fact]
    public void CreateValidator_PassesAnAgentsValidStep_AndUpdateValidatorLeavesSpecsToTheService()
    {
        var invalid = Step(Action("Squid.Nope"));

        new CreateDeploymentStepCommandValidator(ActionSpecChecks.For(aiAgent: true)).Validate(new CreateDeploymentStepCommand { ProcessId = 1, Step = Step(Valid()) }).IsValid.ShouldBeTrue();
        new UpdateDeploymentStepCommandValidator().Validate(new UpdateDeploymentStepCommand { Id = 1, Step = invalid }).IsValid.ShouldBeTrue("an update's spec check compares with the stored step, so it runs in the service");
    }

    // ── An AI agent's update: only what it introduces is refused ────────────

    private static readonly (int, string, (string, string)[]) UiContainers = (7, Containers, [(StatusCheck, "enabled"), ("Squid.Action.EnabledFeatures", "Squid.Features.Ingress"), ("Squid.Action.KubernetesContainers.Replicas", "2")]);

    private static readonly (int, string, (string, string)[]) UiPackage = (8, SpecialVariables.ActionTypes.TentaclePackage, [(SpecialVariables.Action.PackageFeedId, "1"), (SpecialVariables.Action.PackageId, "app"), ("Squid.Action.Package.ScriptFileName", "x.sh")]);

    [Fact]
    public async Task AgentErrorsAsync_AStepAPersonMade_SentBackUnchanged_IsNotRefused()
    {
        var check = ActionSpecChecks.For(true, true, UiContainers, UiPackage);
        var actions = new List<CreateOrUpdateDeploymentActionModel> { Action(7, Containers, UiContainers.Item3), Action(8, SpecialVariables.ActionTypes.TentaclePackage, UiPackage.Item3) };

        (await check.AgentErrorsAsync(1, actions, "Step.Actions", CancellationToken.None)).ShouldBeEmpty();
        check.PrepareForSave(actions, "Step.Actions", agentCall: true).Select(w => w.Key).ShouldBe([StatusCheck, "Squid.Action.EnabledFeatures", "Squid.Action.Package.ScriptFileName"], "what is tolerated is still answered as a warning");
    }

    [Fact]
    public async Task AgentErrorsAsync_ChangingAnInvalidValue_OrAddingAnUnknownKey_IsRefused()
    {
        var check = ActionSpecChecks.For(true, true, UiContainers);
        var actions = new List<CreateOrUpdateDeploymentActionModel> { Action(7, Containers, (StatusCheck, "legacyWait"), ("Squid.Action.EnabledFeatures", "Squid.Features.Ingress"), ("Squid.Action.Replicaz", "3")) };

        var errors = await check.AgentErrorsAsync(1, actions, "Step.Actions", CancellationToken.None);

        errors.Select(e => e.Field).ShouldBe(["Step.Actions[0].Properties[0].PropertyValue", "Step.Actions[0].Properties[2].PropertyName"]);
    }

    [Fact]
    public async Task AgentErrorsAsync_MatchesByPosition_WhenNoActionNamesAnId_AndANewActionTolereatesNothing()
    {
        var check = ActionSpecChecks.For(true, true, UiContainers);
        var positional = new List<CreateOrUpdateDeploymentActionModel> { Action(0, Containers, UiContainers.Item3) };
        var newAction = new List<CreateOrUpdateDeploymentActionModel> { Action(7, Containers, UiContainers.Item3), Action(0, Containers, UiContainers.Item3) };

        (await check.AgentErrorsAsync(1, positional, "Step.Actions", CancellationToken.None)).ShouldBeEmpty();
        (await check.AgentErrorsAsync(1, newAction, "Step.Actions", CancellationToken.None)).Select(e => e.Field).ShouldBe(["Step.Actions[1].Properties[0].PropertyValue", "Step.Actions[1].Properties[1].PropertyName"]);
    }

    [Fact]
    public async Task AgentErrorsAsync_AStoredAliasType_IsTolerated_AndSavedCanonical()
    {
        var stored = (3, SpecialVariables.ActionTypeAliases.ManualIntervention, new[] { (SpecialVariables.Action.ManualInstructions, "Check") });
        var check = ActionSpecChecks.For(true, true, stored);
        var actions = new List<CreateOrUpdateDeploymentActionModel> { Action(3, SpecialVariables.ActionTypeAliases.ManualIntervention, (SpecialVariables.Action.ManualInstructions, "Check twice")) };

        (await check.AgentErrorsAsync(1, actions, "Step.Actions", CancellationToken.None)).ShouldBeEmpty();
        check.PrepareForSave(actions, "Step.Actions", agentCall: true);
        actions[0].ActionType.ShouldBe(SpecialVariables.ActionTypes.Manual);
    }

    // ── Saving: aliases canonical; an agent's values in the declared spelling ─

    [Theory]
    [InlineData(SpecialVariables.ActionTypeAliases.ManualIntervention, SpecialVariables.ActionTypes.Manual)]
    [InlineData(SpecialVariables.ActionTypeAliases.IIS, SpecialVariables.ActionTypes.DeployToIISWebSite)]
    [InlineData(SpecialVariables.ActionTypeAliases.WindowsService, SpecialVariables.ActionTypes.DeployWindowsService)]
    [InlineData(SpecialVariables.ActionTypeAliases.KubernetesKustomize, SpecialVariables.ActionTypes.KubernetesKustomize)]
    public void PrepareForSave_StoresAnAliasAsItsCanonicalType_WithoutAWarningAboutTheName(string alias, string canonical)
    {
        var action = Action(alias, ActionTypeCatalog.Spec(canonical).Example.Select(e => (e.Key, e.Value)).ToArray());

        var warnings = ActionSpecChecks.For(aiAgent: false).PrepareForSave([action], "Step.Actions", agentCall: false);

        action.ActionType.ShouldBe(canonical);
        warnings.ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(BoolAndEnumProperties))]
    public void PrepareForSave_AnAgentsValueInAnotherCase_IsStoredDeclared_AnyoneElsesIsLeftWithAWarning(string actionType, string key, string declared)
    {
        foreach (var variant in new[] { declared.ToLowerInvariant(), declared.ToUpperInvariant() }.Where(v => v != declared))
        {
            var agents = Action(actionType, (key, variant));
            var persons = Action(actionType, (key, variant));

            var agentWarnings = ActionSpecChecks.For(aiAgent: true).PrepareForSave([agents], "Step.Actions", agentCall: true);
            var personWarnings = ActionSpecChecks.For(aiAgent: false).PrepareForSave([persons], "Step.Actions", agentCall: false);

            agents.Properties[0].PropertyValue.ShouldBe(declared, $"{actionType} {key}={variant}");
            (agentWarnings ?? []).ShouldNotContain(w => w.Key == key);
            persons.Properties[0].PropertyValue.ShouldBe(variant);
            personWarnings.ShouldContain(w => w.Key == key && w.Field == "Step.Actions[0].Properties[0].PropertyValue");
        }
    }

    public static TheoryData<string, string, string> BoolAndEnumProperties()
    {
        var data = new TheoryData<string, string, string>();

        foreach (var spec in ActionTypeCatalog.Specs.Where(s => s.Status == ActionTypeStatus.Supported))
        foreach (var property in spec.Properties.Where(p => p.Type is ActionPropertyType.Bool or ActionPropertyType.Enum))
            data.Add(spec.Type, property.Key, property.Type == ActionPropertyType.Bool ? "True" : property.AllowedValues[0].Value);

        return data;
    }

    [Fact]
    public void PrepareForSave_AnswersEveryIssueAsAWarning_WithFieldKeyAndMessage()
    {
        var actions = new List<CreateOrUpdateDeploymentActionModel> { Valid(), Action(Containers, (StatusCheck, "enabled"), ("Squid.Action.EnabledFeatures", "x")) };

        var warnings = ActionSpecChecks.For(aiAgent: false).PrepareForSave(actions, "Step.Actions", agentCall: false);

        warnings.Select(w => (w.Field, w.Key)).ShouldBe([("Step.Actions[1].Properties[0].PropertyValue", StatusCheck), ("Step.Actions[1].Properties[1].PropertyName", "Squid.Action.EnabledFeatures")]);
        warnings[0].Message.ShouldBe($"{StatusCheck} takes True or False, not 'enabled'.");
    }

    [Theory]
    [InlineData("Squid.AzurePowerShell")]
    [InlineData(SpecialVariables.ActionTypes.HttpRequest)]
    public void PrepareForSave_KeepsATypeWithNoBackend_AndWarns(string actionType)
    {
        var action = Action(actionType);

        var warning = ActionSpecChecks.For(aiAgent: false).PrepareForSave([action], "Step.Actions", agentCall: false).ShouldHaveSingleItem();

        action.ActionType.ShouldBe(actionType);
        warning.Field.ShouldBe("Step.Actions[0].ActionType");
        warning.Key.ShouldBeNull();
    }

    [Fact]
    public void PrepareForSave_NothingToSay_IsNull_AndNoActionsIsFine()
    {
        var check = ActionSpecChecks.For(aiAgent: false);

        check.PrepareForSave([Valid()], "Step.Actions", agentCall: false).ShouldBeNull();
        check.PrepareForSave(null, "Step.Actions", agentCall: false).ShouldBeNull();
        check.PrepareForSave([], "Step.Actions", agentCall: false).ShouldBeNull();
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void IsAgentCall_IsAnAiAgentsSubmittedMessageOnly(bool aiAgent, bool submitted, bool expected)
    {
        var check = ActionSpecChecks.For(aiAgent, submitted);

        check.IsAgentCall(new object()).ShouldBe(expected);
        check.IsAgentCall(null).ShouldBeFalse();
    }

    private static CreateOrUpdateDeploymentActionModel Valid() => Action(SpecialVariables.ActionTypes.Script, (SpecialVariables.Action.ScriptBody, "echo hi"), (SpecialVariables.Action.ScriptSyntax, "Bash"));

    private static CreateOrUpdateDeploymentStepModel Step(params CreateOrUpdateDeploymentActionModel[] actions) => new() { Name = "step", Actions = actions.ToList() };

    private static CreateOrUpdateDeploymentActionModel Action(string actionType, params (string Key, string Value)[] properties) => Action(0, actionType, properties);

    private static CreateOrUpdateDeploymentActionModel Action(int id, string actionType, params (string Key, string Value)[] properties) => new()
    {
        Id = id == 0 ? null : id,
        Name = "action",
        ActionType = actionType,
        Properties = ActionSpecChecks.Properties(properties)
    };
}
