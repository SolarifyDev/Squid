using System.Linq;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.OwnSteps;

/// <summary>Steps nobody touched have to be recognised, those of a released Squid too, and every change a person can make has to be seen.</summary>
public class OwnStepsComparisonTests
{
    public static TheoryData<string> Samples => new(PublishedStepsSample.Names);

    // A red row here means that this version asks the owner of every app published with 1.9.17 about steps nobody changed.
    [Theory]
    [MemberData(nameof(Samples))]
    public void StepsMadeBy1917_AreRecognised_WhateverRolesAreAskedForNow(string sample)
    {
        var published = PublishedStepsSample.Read(sample);

        AreAsMade(published.Marker, published.Process()).ShouldBeTrue();
        AreAsMade(published.Marker, published.Process(), "somewhere-else").ShouldBeTrue();
    }

    [Theory]
    [InlineData("dockerfile", "7815e686a71cd075061aa6bae30a6993d660c82dbf89736d85eb0c70089bbc88")]
    public void TheFingerprintOfRecordedSteps_IsTheRecordedOne(string sample, string hash)
    {
        var published = PublishedStepsSample.Read(sample);

        DeploymentPlanFingerprint.Of(OwnStepsReader.PlanOf(OwnStepsReader.Of(published.Process()))).ShouldBe(hash, "this function must not change: what released versions stored could never be compared again");
        published.Marker.PlanHash.ShouldBe(hash);
    }

    public static TheoryData<string> Changes => new(Edits.Keys);

    private static readonly Dictionary<string, Action<DeploymentProcessSnapshotDataDto>> Edits = new()
    {
        ["script"] = p => p.StepSnapshots[1].ActionSnapshots[0].Properties["Squid.Action.Script.ScriptBody"] += "\necho mine",
        ["added action property"] = p => p.StepSnapshots[0].ActionSnapshots[0].Properties["Squid.Action.Package.RunPackageScripts"] = "True",
        ["removed action property"] = p => p.StepSnapshots[0].ActionSnapshots[0].Properties.Remove("Squid.Action.Package.InstallationDirectoryMode"),
        ["another package"] = p => p.StepSnapshots[0].ActionSnapshots[0].Properties[SpecialVariables.Action.PackageId] = "Other",
        ["another feed"] = p => p.StepSnapshots[0].ActionSnapshots[0].Properties[SpecialVariables.Action.PackageFeedId] = "2",
        ["step name"] = p => p.StepSnapshots[0].Name = "Mine",
        ["action name"] = p => p.StepSnapshots[0].ActionSnapshots[0].Name = "Mine",
        ["action type"] = p => p.StepSnapshots[0].ActionSnapshots[0].ActionType = "Squid.Script",
        ["second action"] = p => p.StepSnapshots[0].ActionSnapshots.Add(new DeploymentActionSnapshotDataDto { Name = "Mine", ActionType = "Squid.Script", ActionOrder = 2, IsRequired = true, Properties = new() }),
        ["deleted step"] = p => p.StepSnapshots.RemoveAt(1),
        ["all steps deleted"] = p => p.StepSnapshots.Clear(),
        ["mark taken off"] = p => p.StepSnapshots[1].Properties.Remove(PublishedProjectMarker.OwnedStepProperty),
        ["order"] = p => (p.StepSnapshots[0].StepOrder, p.StepSnapshots[1].StepOrder) = (2, 1),
        ["step disabled"] = p => p.StepSnapshots[1].IsDisabled = true,
        ["step not required"] = p => p.StepSnapshots[1].IsRequired = false,
        ["step type"] = p => p.StepSnapshots[1].StepType = "Other",
        ["condition"] = p => p.StepSnapshots[1].Condition = "Always",
        ["start trigger"] = p => p.StepSnapshots[1].StartTrigger = "StartWithPrevious",
        ["package requirement"] = p => p.StepSnapshots[1].PackageRequirement = "AfterPackageAcquisition",
        ["added step property"] = p => p.StepSnapshots[1].Properties["Squid.Action.MaxParallelism"] = "1",
        ["action disabled"] = p => p.StepSnapshots[1].ActionSnapshots[0].IsDisabled = true,
        ["action not required"] = p => p.StepSnapshots[1].ActionSnapshots[0].IsRequired = false,
        ["worker pool"] = p => p.StepSnapshots[1].ActionSnapshots[0].WorkerPoolId = 4,
        ["project versioning"] = p => p.StepSnapshots[0].ActionSnapshots[0].CanBeUsedForProjectVersioning = true,
        ["only in an environment"] = p => p.StepSnapshots[1].ActionSnapshots[0].Environments = [5],
        ["not in an environment"] = p => p.StepSnapshots[1].ActionSnapshots[0].ExcludedEnvironments = [5],
        ["only in a channel"] = p => p.StepSnapshots[1].ActionSnapshots[0].Channels = [5],
        ["machine roles"] = p => p.StepSnapshots[1].ActionSnapshots[0].MachineRoles = ["db"],
        ["a role in one step only"] = p => p.StepSnapshots[1].Properties[SpecialVariables.Step.TargetRoles] = "db"
    };

    // Both fingerprints: the one a 1.9.17 left, and the one that leaves the roles out.
    [Theory]
    [MemberData(nameof(Changes))]
    public void EveryChangeOfAPerson_IsSeen_AndMakesTheStepsOthers(string change)
    {
        var published = PublishedStepsSample.Read("dockerfile");
        var now = NowMarker(published);
        var process = published.Process();
        var before = OwnStepsComparison.Sha256(OwnStepsReader.Of(process));

        AreAsMade(now, process).ShouldBeTrue("or the rows below prove nothing");
        Edits[change](process);

        AreAsMade(published.Marker, process).ShouldBeFalse();
        AreAsMade(now, process).ShouldBeFalse();
        OwnStepsComparison.Sha256(OwnStepsReader.Of(process)).ShouldNotBe(before);
    }

    // The old fingerprint has the roles of that time in it. New roles are tried as well; when none fits it cannot be told, and it is asked.
    [Theory]
    [InlineData(false, "api", "web", true)]
    [InlineData(false, "web,api", "x", true)]
    [InlineData(false, "api", "x", false)]
    [InlineData(true, "api", "x", true)]
    [InlineData(true, "api,db", "x", true)]
    public void AnotherRoleInEveryStep_IsNoChangeOfTheSteps(bool hasNewHash, string stored, string asked, bool same)
    {
        var published = PublishedStepsSample.Read("dockerfile");
        var process = published.Process();

        foreach (var step in process.StepSnapshots) step.Properties[SpecialVariables.Step.TargetRoles] = stored;

        AreAsMade(hasNewHash ? NowMarker(published) : published.Marker, process, asked).ShouldBe(same);
    }

    // Order, ids and a person's own steps are none of what an answer is about; the roles are, because a rebuild may lose them.
    [Fact]
    public void WhatAnAnswerIsAbout_IsTheContentOfPublishingsSteps()
    {
        var process = PublishedStepsSample.Read("dockerfile").Process();
        var sha = OwnStepsComparison.Sha256(OwnStepsReader.Of(process));

        process.StepSnapshots.Reverse();
        process.StepSnapshots.Add(new DeploymentStepSnapshotDataDto { Id = 9, Name = "Mine", StepOrder = 3, Properties = new(), ActionSnapshots = [] });
        foreach (var step in process.StepSnapshots) (step.Id, step.Properties) = (step.Id + 100, step.Properties.Reverse().ToDictionary(p => p.Key, p => p.Value));

        OwnStepsComparison.Sha256(OwnStepsReader.Of(process)).ShouldBe(sha);
        sha.ShouldMatch("^[0-9a-f]{64}$");

        foreach (var step in process.StepSnapshots) step.Properties[SpecialVariables.Step.TargetRoles] = "db";
        OwnStepsComparison.Sha256(OwnStepsReader.Of(process)).ShouldNotBe(sha);
    }

    private static PublishedProjectMarker NowMarker(PublishedStepsSample published) => published.Marker with { StepsHash = DeploymentPlanFingerprint.WithoutRoles(OwnStepsReader.PlanOf(OwnStepsReader.Of(published.Process()))) };

    private static bool AreAsMade(PublishedProjectMarker marker, DeploymentProcessSnapshotDataDto process, params string[] askedRoles) => OwnStepsComparison.AreAsMade(marker, OwnStepsReader.Of(process), PublishedStepsSample.FeedId, askedRoles);
}
