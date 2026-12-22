using System.Linq;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers.Deployments;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Deployments.PromptedVariables;

/// <summary>
/// The prompted variables a deployment preview describes and a plan of it blocks on: one rule with the run (a required prompt with no value given
/// and no default), sensitive values taken from <c>sensitiveFormValues</c>, stored encrypted and read back decrypted.
/// </summary>
public class PromptedFormValuesTests
{
    private static VariableDto Prompt(string name, bool required = true, bool sensitive = false, string value = "", string label = null) => new() { Name = name, PromptLabel = label ?? name, PromptRequired = required, IsSensitive = sensitive, Value = value };

    [Fact]
    public void NoPromptedVariable_DescribesNone()
    {
        PromptedFormValues.Describe([new VariableDto { Name = "Plain", Value = "x" }], new Dictionary<string, string>()).ShouldBeNull();
    }

    [Theory]
    [InlineData(true, null, "", true)]          // required, nothing given, no default → missing
    [InlineData(true, "given", "", false)]      // a value given
    [InlineData(true, null, "default", false)]  // a default
    [InlineData(true, "", "", true)]            // an empty value is no value
    [InlineData(false, null, "", false)]        // optional
    public void Missing_IsTheRuleTheRunRefusesBy(bool required, string given, string defaultValue, bool missing)
    {
        var variable = Prompt("Region", required, value: defaultValue);
        var form = given == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Region"] = given };

        PromptedFormValues.Describe([variable], form).Single().IsMissing.ShouldBe(missing);
        PromptedVariableMerger.ValidateRequiredPrompts([variable], form).Count.ShouldBe(missing ? 1 : 0, "the preview and the run must agree");
    }

    [Fact]
    public void ScopedValuesOfOneName_DescribeOnePrompt_SensitiveIfAnyIs()
    {
        var described = PromptedFormValues.Describe([Prompt("Db.Password", value: "dev-default"), Prompt("Db.Password", sensitive: true), Prompt("Region", required: false)], new Dictionary<string, string>());

        described.Select(d => d.Name).ShouldBe(["Db.Password", "Region"]);
        described[0].IsSensitive.ShouldBeTrue();
        described[0].IsMissing.ShouldBeTrue("one of its values has no default, so the run refuses it");
        described[1].IsRequired.ShouldBeFalse();
    }

    [Fact]
    public void Effective_TakesTheSensitiveValue_ForANameGivenTwice()
    {
        var effective = PromptedFormValues.Effective(new Dictionary<string, string> { ["A"] = "plain", ["B"] = "b" }, new Dictionary<string, string> { ["A"] = "secret" });

        effective.ShouldBe(new Dictionary<string, string> { ["A"] = "secret", ["B"] = "b" });
    }

    [Fact]
    public void SensitiveValues_AreStoredEncrypted_AndReadBackDecrypted()
    {
        var protector = new Mock<IAtRestSecretProtector>();
        protector.Setup(p => p.Protect("s3cret", PromptedFormValues.Context)).Returns("v2:cipher");
        protector.Setup(p => p.Unprotect("v2:cipher", PromptedFormValues.Context)).Returns("s3cret");

        var stored = PromptedFormValues.Protected(new Dictionary<string, string> { ["Db.Password"] = "s3cret" }, protector.Object);
        var read = PromptedFormValues.Unprotected(new DeploymentRequestPayload { FormValues = new Dictionary<string, string> { ["Region"] = "eu" }, SensitiveFormValues = stored }, protector.Object);

        stored.ShouldBe(new Dictionary<string, string> { ["Db.Password"] = "v2:cipher" });
        read.ShouldBe(new Dictionary<string, string> { ["Region"] = "eu", ["Db.Password"] = "s3cret" });
        PromptedFormValues.Protected(new Dictionary<string, string>(), protector.Object).ShouldBeNull("a deployment without sensitive values stores none, so its JSON is what it always was");
    }

    // Scoped as the run and the imported-secret check scope a deployment's variables: environment and channel decide; a target-level scope is not
    // known before targets are chosen, so it never excludes.
    [Theory]
    [InlineData(VariableScopeType.Environment, "3", true)]
    [InlineData(VariableScopeType.Environment, "Production", true)]
    [InlineData(VariableScopeType.Environment, "9", false)]
    [InlineData(VariableScopeType.Channel, "4", true)]
    [InlineData(VariableScopeType.Channel, "5", false)]
    [InlineData(VariableScopeType.Role, "db", true)]
    [InlineData(VariableScopeType.Machine, "42", true)]
    public void APrompt_AppliesToTheDeployment_ByItsDeploymentLevelScopes(VariableScopeType type, string value, bool applies)
    {
        var scoped = Prompt("Region");

        scoped.Scopes = [new VariableScopeDto { ScopeType = type, ScopeValue = value }];

        PromptedFormValues.ApplyingTo([scoped], new VariableScopeContext { EnvironmentId = 3, EnvironmentName = "Production", ChannelId = 4, ChannelName = "Default" }).Count.ShouldBe(applies ? 1 : 0);
    }

    [Fact]
    public void AValueFromSensitiveFormValues_MarksItsPromptSensitive_ForMasking()
    {
        var plain = Prompt("Token");
        var other = Prompt("Region");

        PromptedFormValues.MarkSensitive([plain, other], new Dictionary<string, string> { ["Token"] = "abc" });

        (plain.IsSensitive, other.IsSensitive).ShouldBe((true, false));
    }

    // ── A sensitive value given as a plain one ──────────────────────────────

    private static Dictionary<string, string> Map(params (string Name, string Value)[] entries) => entries.ToDictionary(e => e.Name, e => e.Value);

    [Fact]
    public void APlainValue_OfAPromptDeclaredSensitive_MovesToTheSensitiveValues_TheOthersStay()
    {
        var (form, sensitive) = PromptedFormValues.SeparateSensitive(Map(("Db.Password", "hunter2"), ("Region", "eu")), null, [Prompt("Db.Password", sensitive: true), Prompt("Region")]);

        form.ShouldBe(Map(("Region", "eu")));
        sensitive.ShouldBe(Map(("Db.Password", "hunter2")));
    }

    [Fact]
    public void ANameGivenInBoth_KeepsTheSensitiveValue_ThePlainOneIsDropped_AsTheRunPicksTheSensitiveOne()
    {
        var (form, sensitive) = PromptedFormValues.SeparateSensitive(Map(("Db.Password", "plain")), Map(("Db.Password", "secret")), [Prompt("Db.Password", sensitive: true)]);

        form.ShouldBeEmpty();
        sensitive.ShouldBe(Map(("Db.Password", "secret")));
    }

    [Fact]
    public void ADeclaration_IsFoundAmongScopedValuesOfTheName_AnyOneBeingSensitiveIsEnough()
    {
        var (form, sensitive) = PromptedFormValues.SeparateSensitive(Map(("Db.Password", "x")), null, [Prompt("Db.Password", value: "dev-default"), Prompt("Db.Password", sensitive: true)]);

        (form.Count, sensitive.Count).ShouldBe((0, 1));
    }

    [Fact]
    public void WhatIsNotASensitivePrompt_IsLeftWhereItWas()
    {
        var plainSensitive = new VariableDto { Name = "Api.Key", Value = "v", IsSensitive = true };
        var form = Map(("Api.Key", "a"), ("Unknown", "b"), ("Empty", ""));

        var (kept, sensitive) = PromptedFormValues.SeparateSensitive(form, null, [plainSensitive, Prompt("Empty", sensitive: true)]);

        kept.ShouldBe(form, "a variable that is not a prompt takes no value from the form; an empty value hides nothing");
        sensitive.ShouldBeEmpty();
    }

    [Fact]
    public void WhatTheRunReads_IsTheSameBeforeAndAfter()
    {
        var variables = new[] { Prompt("Db.Password", sensitive: true), Prompt("Token", sensitive: true), Prompt("Region") };
        var form = Map(("Db.Password", "plain"), ("Token", "t"), ("Region", "eu"), ("Extra", "x"));
        var given = Map(("Db.Password", "secret"));

        var (movedForm, movedSensitive) = PromptedFormValues.SeparateSensitive(form, given, variables);

        PromptedFormValues.Effective(movedForm, movedSensitive).OrderBy(p => p.Key).ToList().ShouldBe(PromptedFormValues.Effective(form, given).OrderBy(p => p.Key).ToList());
    }

    [Fact]
    public void TheCallersValues_AreNeverChangedInPlace()
    {
        var form = Map(("Db.Password", "x"));

        PromptedFormValues.SeparateSensitive(form, null, [Prompt("Db.Password", sensitive: true)]);

        form.ShouldBe(Map(("Db.Password", "x")));
    }

    // ── The plan's blockers ─────────────────────────────────────────────────

    private static DeploymentPreviewResult PreviewWith(params DeploymentPromptedVariableResult[] prompted) => new() { CanDeploy = true, PromptedVariables = prompted.ToList() };

    private static DeploymentPromptedVariableResult Described(string name, bool sensitive, bool missing) => new() { Name = name, Label = $"{name} label", IsRequired = true, IsSensitive = sensitive, IsMissing = missing };

    [Fact]
    public void MissingPrompts_BlockThePlan_NamingEachAndWhereItGoes()
    {
        var blocker = CreateDeploymentPreviewer.PromptBlockersOf(new CreateDeploymentCommand(), PreviewWith(Described("Region", false, true), Described("Db.Password", true, true), Described("Given", false, false)), isAiAgent: true).ShouldHaveSingleItem();

        blocker.Code.ShouldBe(PlanIssueCodes.PromptedVariableMissing);
        blocker.Message.ShouldContain("'Region label' (Region, in formValues)");
        blocker.Message.ShouldContain("'Db.Password label' (Db.Password, sensitive: in sensitiveFormValues");
        blocker.Message.ShouldNotContain("Given");
    }

    [Theory]
    [InlineData(true, 1)]   // an agent wrote the value out: it went through the model
    [InlineData(false, 0)]  // a person may (as the UI always did)
    public void ASensitivePromptWrittenIntoFormValues_IsRefusedForAnAgentOnly(bool isAiAgent, int refused)
    {
        var command = new CreateDeploymentCommand { FormValues = new Dictionary<string, string> { ["Db.Password"] = "hunter2" } };

        var blockers = CreateDeploymentPreviewer.PromptBlockersOf(command, PreviewWith(Described("Db.Password", true, false)), isAiAgent);

        blockers.Count(b => b.Code == PlanIssueCodes.SecretInPlainArgument).ShouldBe(refused);
        blockers.ShouldAllBe(b => b.Field == "/body/formValues/Db.Password" && !b.Message.Contains("hunter2"));
    }

    [Fact]
    public void NoPrompts_NoBlockers()
    {
        CreateDeploymentPreviewer.PromptBlockersOf(new CreateDeploymentCommand(), new DeploymentPreviewResult(), true).ShouldBeEmpty();
    }

    [Fact]
    public async Task ThePreviewer_AddsThePromptBlockers_ToThePlan()
    {
        var deployments = new Mock<IDeploymentService>();
        deployments.Setup(d => d.PreviewCreateDeploymentAsync(It.IsAny<CreateDeploymentCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(PreviewWith(Described("Region", false, true)));
        var origin = new Mock<ICallerOriginAccessor>();
        var preview = new PlanOperationPreviewDto();

        await new CreateDeploymentPreviewer(deployments.Object, origin.Object, new Mock<IEnvironmentReach>().Object).PreviewAsync(new CreateDeploymentCommand(), preview, CancellationToken.None);

        preview.Blockers.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.PromptedVariableMissing);
    }
}
