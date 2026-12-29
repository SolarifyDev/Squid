using System.Linq;
using Squid.Core.Validators.Apps;
using Squid.Core.Validators.Publishing;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Publishing;
using Squid.Message.Commands;

namespace Squid.UnitTests.Validators.Publishing;

/// <summary>All three commands that can say what happens to changed steps hold the same rules, and only replacing them is a person's decision.</summary>
public class StepsAnswerRulesTests
{
    private static readonly string Sha = new('a', 64);

    [Theory]
    [InlineData(null, false, true)]
    [InlineData("keep", false, true)]
    [InlineData("replace", true, true)]
    [InlineData("replace", false, false)]
    [InlineData("Replace", true, false)]
    [InlineData("", false, false)]
    public void TheAnswer_IsOneOfTwo_AndReplacingNamesTheSteps(string steps, bool hasSha, bool valid)
    {
        foreach (var errors in ErrorsOf(steps, hasSha ? Sha : null)) (errors.Count == 0).ShouldBe(valid);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("zz")]
    public void AShaThatIsNone_IsRefused(string sha)
    {
        foreach (var errors in ErrorsOf("keep", sha)) errors.ShouldBe(["StepsSha256"]);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("keep", 0)]
    [InlineData("replace", 1)]
    public void OnlyReplacing_IsAPersonsDecision(string steps, int decisions)
    {
        ITakesPersonsDecision[] commands = [new PublishPackageCommand { Steps = steps }, new PublishAppCommand { Steps = steps }, new StartAppSetupCommand { Steps = steps }];

        foreach (var command in commands) command.PersonsDecisions.Count.ShouldBe(decisions);
    }

    [Theory]
    [InlineData(null, 0, 0)]
    [InlineData("", 1, 0)]
    [InlineData("/data", 1, 0)]
    public void TheFolderOfAnAppThatExists_IsAPersonsDecision(string folder, int decisions, int ofANewApp)
    {
        var package = new PublishPackageCommand();
        if (folder != null) package.Inputs["KEEPFOLDER"] = folder;

        ITakesPersonsDecision[] existing = [package, new PublishAppCommand { ProjectId = 7, KeepFolder = folder }, new StartAppSetupCommand { ProjectId = 7, KeepFolder = folder }];
        ITakesPersonsDecision[] news = [new PublishAppCommand { KeepFolder = folder }, new StartAppSetupCommand { KeepFolder = folder }];

        foreach (var command in existing) command.PersonsDecisions.Count.ShouldBe(decisions);
        foreach (var command in news) command.PersonsDecisions.Count.ShouldBe(ofANewApp);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 1)]
    [InlineData("postgresql", 1)]
    public void ADatabase_IsAPersonsDecision_AlsoForANewApp(string kind, int decisions)
    {
        var package = new PublishPackageCommand();
        if (kind != null) package.Inputs["DATABASE"] = kind;

        ITakesPersonsDecision[] commands = [package, new PublishAppCommand { Database = kind }, new PublishAppCommand { ProjectId = 7, Database = kind }, new StartAppSetupCommand { Database = kind }];

        foreach (var command in commands) command.PersonsDecisions.Count.ShouldBe(decisions);
    }

    private static List<string>[] ErrorsOf(string steps, string sha) =>
    [
        Names(new PublishPackageCommandValidator().Validate(new PublishPackageCommand { Steps = steps, StepsSha256 = sha })),
        Names(new PublishAppCommandValidator().Validate(new PublishAppCommand { Steps = steps, StepsSha256 = sha })),
        Names(new StartAppSetupCommandValidator().Validate(new StartAppSetupCommand { Steps = steps, StepsSha256 = sha }))
    ];

    private static List<string> Names(FluentValidation.Results.ValidationResult result) => result.Errors.Select(e => e.PropertyName).Where(n => n.StartsWith("Steps", StringComparison.Ordinal)).ToList();
}
