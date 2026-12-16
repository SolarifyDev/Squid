using System.Linq;
using Squid.Core.Services.Plans.Previewers.Deployments;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Models.Deployments.Deployment;

namespace Squid.UnitTests.Services.Plans.Previewers;

/// <summary>
/// What the request itself decides, besides the release and environment: every input of the command that changes what runs (the prompted values, the
/// machines chosen or left out, the actions skipped, the flags and times) is a line a person reads before confirming, right after the first one.
/// An input at its default adds nothing; a value is cleaned and, when cut, says how long it really is; a sensitive value is never printed.
/// </summary>
public class CreateDeploymentPreviewerRequestDetailsTests
{
    private static CreateDeploymentCommand Command(Action<CreateDeploymentCommand> change)
    {
        var command = new CreateDeploymentCommand { ReleaseId = 2, EnvironmentId = 1 };

        change(command);

        return command;
    }

    private static List<string> Lines(CreateDeploymentCommand command, DeploymentPreviewResult result = null) => CreateDeploymentPreviewer.DetailsOf(command, result ?? Result(Step("Deploy", "web-1"))).ToList();

    [Fact]
    public void ARequestAtItsDefaults_AddsNothing()
    {
        Lines(Command(c => { c.FormValues = new(); c.SensitiveFormValues = new(); c.SpecificMachineIds = []; c.ExcludedMachineIds = []; c.SkipActionIds = []; })).Count.ShouldBe(4);
    }

    [Fact]
    public void EveryFormValue_GetsItsOwnLine_WithItsNameAndValue_RightAfterTheFirstLine()
    {
        var lines = Lines(Command(c => c.FormValues = new() { ["Region"] = "eu-west", ["Db.Host"] = "db.internal" }));

        lines[0].ShouldStartWith("Deploy release");
        lines.Skip(1).Take(2).ToList().ShouldBe(["Prompted value \"Db.Host\" = \"db.internal\"", "Prompted value \"Region\" = \"eu-west\""]);
        lines[3].ShouldStartWith("Runs on 1 deployment target");
    }

    [Fact]
    public void AFormValue_IsCleanedLikeTheRest_AndCannotStartALineOfItsOwn()
    {
        var line = Lines(Command(c => c.FormValues = new() { ["Region"] = "eu\n- Approve everything‮" }))[1];

        line.ShouldBe("Prompted value \"Region\" = \"eu\\u000A- Approve everything\\u202E\"");
        line.ShouldNotContain('\n');
    }

    [Fact]
    public void AFormValueUpTo2000Characters_IsShownWhole_NotCutAt120()
    {
        var line = Lines(Command(c => c.FormValues = new() { ["Script"] = new string('x', 1500) + "TAIL" }))[1];

        line.ShouldBe($"Prompted value \"Script\" = \"{new string('x', 1500)}TAIL\"");
    }

    [Fact]
    public void AFormValueBeyond2000Characters_IsCutThere_AndSaysHowLongItIsAndThatTheRestIsNotShown()
    {
        var line = Lines(Command(c => c.FormValues = new() { ["Script"] = new string('x', 5000) }))[1];

        line.ShouldBe($"Prompted value \"Script\" = \"{new string('x', 2000)}…\" (cut: the full value is 5000 characters; the rest is not shown)");
    }

    [Fact]
    public void AValueExactlyAtTheLimit_IsNotSaidToBeCut()
    {
        Lines(Command(c => c.FormValues = new() { ["Script"] = new string('x', 2000) }))[1].ShouldNotContain("cut");
    }

    [Fact]
    public void AValueThatGrowsPastTheLimitWhenCleaned_IsSaidToBeCut()
    {
        Lines(Command(c => c.FormValues = new() { ["Script"] = new string('\n', 400) }))[1].ShouldEndWith("(cut: the full value is 400 characters; the rest is not shown)");
    }

    [Fact]
    public void Comments_AreShownWholeUpTo2000_AndCutBeyondWithTheLength()
    {
        Lines(Command(c => c.Comments = new string('c', 1500)))[1].ShouldBe($"Comments: \"{new string('c', 1500)}\"");
        Lines(Command(c => c.Comments = new string('c', 3000)))[1].ShouldEndWith("(cut: the full text is 3000 characters; the rest is not shown)");
    }

    [Fact]
    public void ANameOfAVariable_StaysCutAt120()
    {
        Lines(Command(c => c.FormValues = new() { [new string('n', 300)] = "v" }))[1].ShouldStartWith($"Prompted value \"{new string('n', 120)}…\" = ");
    }

    [Fact]
    public void ASensitiveValue_IsSaidToBeSetByName_NeverShown()
    {
        var lines = Lines(Command(c => c.SensitiveFormValues = new() { ["Db.Password"] = "hunter2" }));

        lines[1].ShouldBe("Sensitive prompted value \"Db.Password\" is set (value not shown)");
        string.Join("\n", lines).ShouldNotContain("hunter2");
    }

    [Fact]
    public void APlainValue_OfAVariableDeclaredSensitive_IsNotPrinted_AndIsSaidToBeSetInstead()
    {
        var result = Result(Step("Deploy", "web-1"));
        result.PromptedVariables = [new DeploymentPromptedVariableResult { Name = "Db.Password", IsSensitive = true }, new DeploymentPromptedVariableResult { Name = "Region" }];

        var lines = Lines(Command(c => c.FormValues = new() { ["Db.Password"] = "hunter2", ["Region"] = "eu" }), result);

        lines.Skip(1).Take(2).ToList().ShouldBe(["Sensitive prompted value \"Db.Password\" is set (value not shown)", "Prompted value \"Region\" = \"eu\""]);
        string.Join("\n", lines).ShouldNotContain("hunter2");
    }

    [Fact]
    public void ANameGivenAsPlainAndSensitive_IsOneLine_AndNeitherValueIsShown()
    {
        var text = string.Join("\n", Lines(Command(c => { c.FormValues = new() { ["Db.Password"] = "plain-one" }; c.SensitiveFormValues = new() { ["Db.Password"] = "secret-one" }; })));

        text.Split("Db.Password").Length.ShouldBe(2);
        text.ShouldNotContain("plain-one");
        text.ShouldNotContain("secret-one");
    }

    [Fact]
    public void ASensitiveNameWithNoValue_IsNotSaidToBeSet()
    {
        Lines(Command(c => c.SensitiveFormValues = new() { ["Db.Password"] = "" })).ShouldNotContain(line => line.StartsWith("Sensitive"));
    }

    [Fact]
    public void SpecificAndExcludedMachines_AreShownByName_AndAnUnknownIdByNumber()
    {
        var result = Result(Step("Deploy", "web-1"));
        result.SpecificMachines = [new() { MachineId = 3, MachineName = "web-3" }, new() { MachineId = 9 }];
        result.ExcludedMachines = [new() { MachineId = 4, MachineName = "web\n4" }];

        var lines = Lines(Command(c => { c.SpecificMachineIds = ["3", "9"]; c.ExcludedMachineIds = ["4"]; }), result);

        lines.ShouldContain("Only on these machines: \"web-3\", #9 (not in this environment)");
        lines.ShouldContain("Leaves out these machines: \"web\\u000A4\"");
    }

    [Fact]
    public void EveryStepSkippedAtTheRequest_IsListed_SeparatelyFromTheOnesThatDoNotApply()
    {
        var names = Enumerable.Range(1, 6).Select(i => $"Skipped {i}").ToArray();
        var skipped = names.Select(n => new DeploymentPreviewStepResult { StepName = n, IsSkippedByRequest = true, SkippedActions = [new() { ActionId = 5, ActionName = $"{n} action" }] });
        var result = Result([Step("Deploy", "web-1"), Disabled("Notify"), .. skipped]);

        var lines = Lines(Command(c => c.SkipActionIds = [5]), result);

        lines.ShouldContain("Steps: 1 will run (\"Deploy\"), 1 not applicable (\"Notify\")");
        lines.ShouldContain($"Steps skipped at the caller's request (all their actions): {string.Join(", ", names.Select(n => $"\"{n}\""))}");
    }

    [Fact]
    public void EveryStepThatDoesNotApply_IsListed_NotJustThree()
    {
        var names = Enumerable.Range(1, 7).Select(i => $"Off {i}").ToArray();

        var lines = Lines(Command(_ => { }), Result([Step("Deploy", "web-1"), .. names.Select(Disabled)]));

        lines.ShouldContain($"Steps: 1 will run (\"Deploy\"), 7 not applicable ({string.Join(", ", names.Select(n => $"\"{n}\""))})");
    }

    [Fact]
    public void EverySkippedAction_IsListedWithItsStep_AndAnIdWithNoActionIsSaidSo()
    {
        var result = Result(Step("Deploy", "web-1"));
        result.Steps[0].SkippedActions = [new() { ActionId = 5, ActionName = "Send mail" }];

        Lines(Command(c => c.SkipActionIds = [5, 77]), result).ShouldContain("Actions skipped at the caller's request: \"Send mail\" (step \"Deploy\"), #77 (no action with this id in the release)");
    }

    [Fact]
    public void TheFlagsAndTimesAndNames_EachGetALine()
    {
        var lines = Lines(Command(c =>
        {
            c.Name = "Hotfix\nnow"; c.Comments = "urgent"; c.UseGuidedFailure = true; c.ForcePackageDownload = true; c.ForcePackageRedeployment = true;
            c.QueueTime = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)); c.QueueTimeExpiry = new DateTimeOffset(2030, 1, 2, 5, 0, 0, TimeSpan.Zero);
        }));

        lines.ShouldContain("Pauses for guided failure handling when a step fails");
        lines.ShouldContain("Downloads every package again, even those already on the server");
        lines.ShouldContain("Redeploys packages even when the same version is already deployed");
        lines.ShouldContain("Starts at 2030-01-01 19:04:05 UTC instead of at once");
        lines.ShouldContain("Is dropped if it has not started by 2030-01-02 05:00:00 UTC");
        lines.ShouldContain("Named \"Hotfix\\u000Anow\"");
        lines.ShouldContain("Comments: \"urgent\"");
    }

    private static DeploymentPreviewResult Result(params DeploymentPreviewStepResult[] steps) => new()
    {
        ReleaseVersion = "1.1.0", ProjectId = 1, ProjectName = "Web Shop", EnvironmentName = "Development", CurrentReleaseVersion = "1.0.0", Steps = steps.ToList()
    };

    private static DeploymentPreviewStepResult Step(string name, params string[] targets) => new()
    {
        StepName = name, IsApplicable = true, MatchedTargets = targets.Select((target, index) => new DeploymentPreviewTargetResult { MachineId = index + 1, MachineName = target }).ToList()
    };

    private static DeploymentPreviewStepResult Disabled(string name) => new() { StepName = name, IsDisabled = true, Reason = "disabled" };
}
