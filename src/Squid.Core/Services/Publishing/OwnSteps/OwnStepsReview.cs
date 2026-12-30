using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.Publishing.OwnSteps;

/// <summary>The steps of an app as they are now, held against what publishing made.</summary>
public sealed class OwnStepsReview(PublishedProjectMarker marker, DeploymentProcessSnapshotDataDto process, bool areAsMade)
{
    private string _sha256;

    /// <summary>The steps publishing owns, in order. Empty when somebody deleted them all, or took its mark off them.</summary>
    public List<DeploymentStepSnapshotDataDto> Steps { get; } = OwnStepsReader.Of(process);

    public PublishedProjectMarker Marker { get; } = marker;

    /// <summary>Somebody changed them, or it cannot be told that nobody did.</summary>
    public bool AreChanged { get; } = !areAsMade;

    public string Sha256 => _sha256 ??= OwnStepsComparison.Sha256(Steps);

    public List<string> Names => Steps.ConvertAll(s => s.Name);

    /// <summary>Whether a person said before that they stay as they are.</summary>
    public bool AreKept => Marker.KeepsSteps && AreChanged;

    /// <summary>Whether a step that runs, publishing's or a person's, has this text in one of its settings.</summary>
    public bool Mention(string text) => Mention(process, text);

    /// <summary>As the other, of the steps of a release.</summary>
    public static bool Mention(DeploymentProcessSnapshotDataDto steps, string text) => ActionsThatRun(steps.StepSnapshots).SelectMany(a => a.Properties.Values).Any(v => v?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Whether one of publishing's steps still deploys the app's package.</summary>
    public bool DeployThePackage => ActionsThatRun(Steps).Any(a => string.Equals(a.Properties.GetValueOrDefault(SpecialVariables.Action.PackageId), Marker.PackageId, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<DeploymentActionSnapshotDataDto> ActionsThatRun(IEnumerable<DeploymentStepSnapshotDataDto> steps) => steps.Where(s => !s.IsDisabled).SelectMany(s => s.ActionSnapshots).Where(a => !a.IsDisabled);
}
