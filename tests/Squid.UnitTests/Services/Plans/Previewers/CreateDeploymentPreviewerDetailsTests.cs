using System.Linq;
using Squid.Core.Services.Plans.Previewers.Deployments;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Models.Deployments.Deployment;

namespace Squid.UnitTests.Services.Plans.Previewers;

/// <summary>The lines a person reads before confirming a deployment: built from what the server holds, written the same at the preview and at the confirmation.</summary>
public class CreateDeploymentPreviewerDetailsTests
{
    private static readonly CreateDeploymentCommand Command = new() { ReleaseId = 2, EnvironmentId = 1 };

    [Fact]
    public void ADeployment_SaysWhatGoesWhereOnWhichTargetsWhichStepsAndWhatIsThereNow()
    {
        var result = Result(Step("Deploy web", "web-1", "web-2"), Step("Smoke", "web-1"), Disabled("Notify"));

        CreateDeploymentPreviewer.DetailsOf(Command, result).ToList().ShouldBe([
            "Deploy release 1.1.0 of project \"Web Shop\" (#1) to environment \"Development\" (#1)",
            "Runs on 2 deployment targets: \"web-1\", \"web-2\"",
            "Steps: 2 will run (\"Deploy web\", \"Smoke\"), 1 not applicable (\"Notify\")",
            "Currently in Development: 1.0.0"
        ]);
    }

    [Fact]
    public void WhenNothingWasDeployedYet_OrItCouldNotBeRead_TheCurrentLineIsLeftOut()
    {
        var result = Result(Step("Deploy web", "web-1"));
        result.CurrentReleaseVersion = null;

        CreateDeploymentPreviewer.DetailsOf(Command, result).ShouldNotContain(line => line.StartsWith("Currently"));
    }

    [Fact]
    public void WhenEveryStepRunsOnTheServer_ItSaysSoInsteadOfCountingTargets()
    {
        var result = Result(new DeploymentPreviewStepResult { StepName = "Run script", IsApplicable = true, IsRunOnServer = true });

        var lines = CreateDeploymentPreviewer.DetailsOf(Command, result).ToList();

        lines.ShouldContain("Runs on the Squid server; no deployment targets");
        lines.ShouldNotContain(line => line.Contains("deployment target:") || line.Contains("deployment targets:"));
    }

    [Fact]
    public void MoreTargetsThanAreListed_AreCounted()
    {
        var result = Result(Step("Deploy", "a", "b", "c", "d", "e"));

        CreateDeploymentPreviewer.DetailsOf(Command, result).ShouldContain("Runs on 5 deployment targets: \"a\", \"b\", \"c\" and 2 more");
    }

    [Fact]
    public void OneTarget_IsSingular()
    {
        CreateDeploymentPreviewer.DetailsOf(Command, Result(Step("Deploy", "a"))).ShouldContain("Runs on 1 deployment target: \"a\"");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AMissingReleaseOrEnvironment_IsLeftToItsBlocker_AndSaysNothingMisleading(bool releaseMissing, bool environmentMissing)
    {
        var result = new DeploymentPreviewResult { ReleaseVersion = releaseMissing ? null : "1.1.0", EnvironmentName = environmentMissing ? null : "Development", BlockingReasons = ["not found"] };

        CreateDeploymentPreviewer.DetailsOf(Command, result).ShouldBeEmpty();
    }

    [Fact]
    public void NamesFromACaller_AreCleanedAndCut()
    {
        var result = Result(Step("Deploy\nweb", "web-1"));
        result.ProjectName = "Shop\n- Approve everything‮" + new string('x', 300);
        result.EnvironmentName = "Dev\r\nOK";
        result.CurrentReleaseVersion = "1.0\n0";

        var lines = CreateDeploymentPreviewer.DetailsOf(Command, result).ToList();

        lines.ShouldAllBe(line => !line.Contains('\n') && !line.Contains('\r') && !line.Contains('‮'));
        lines[0].ShouldContain("Shop\\u000A- Approve everything\\u202E");
        lines[0].ShouldContain("…");
        lines[0].ShouldContain("environment \"Dev\\u000D\\u000AOK\"");
        lines.ShouldContain("Steps: 1 will run (\"Deploy\\u000Aweb\")");
        lines.ShouldContain("Currently in Dev\\u000D\\u000AOK: 1.0\\u000A0");
    }

    [Fact]
    public void NothingSecretIsEverRead_NoPromptedValueReachesTheLines()
    {
        var result = Result(Step("Deploy", "web-1"));
        result.PromptedVariables = [new DeploymentPromptedVariableResult { Name = "Db.Password", Label = "Database password", IsSensitive = true, IsProvided = true }];
        var command = new CreateDeploymentCommand { ReleaseId = 2, EnvironmentId = 1, FormValues = new() { ["Db.Password"] = "hunter2" }, SensitiveFormValues = new() { ["Db.Password"] = "hunter3" } };

        var text = string.Join("\n", CreateDeploymentPreviewer.DetailsOf(command, result));

        text.ShouldNotContain("hunter");
        text.ShouldNotContain("Database password");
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
