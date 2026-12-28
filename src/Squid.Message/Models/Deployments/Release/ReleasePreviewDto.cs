using System.Text.Json.Serialization;

namespace Squid.Message.Models.Deployments.Release;

/// <summary>
/// What creating a release would store, found without writing anything: the channel (the one given, or the project's default), the version (the one given,
/// or the next after the channel's latest release), the lifecycle it follows, and every package step's version with where it came from. Each problem that
/// would refuse the release is listed; a release with none can be created as shown. A channel or version an earlier operation of the plan gives is only
/// known when the plan is applied: it is marked so, and what depends on it is worked out then.
/// </summary>
public class ReleasePreviewDto
{
    public int ProjectId { get; set; }

    public string ProjectName { get; set; }

    public int ChannelId { get; set; }

    public string ChannelName { get; set; }

    /// <summary>True when no channel was given and the project's default channel is used.</summary>
    public bool ChannelIsProjectDefault { get; set; }

    /// <summary>True when an earlier operation of the plan gives the channel: <see cref="ChannelId"/> is 0 until the plan is applied.</summary>
    public bool ChannelFromEarlierOperation { get; set; }

    /// <summary>Empty when no version was given and none can be worked out.</summary>
    public string Version { get; set; }

    public ReleaseVersionSource VersionSource { get; set; }

    /// <summary>The channel's latest release the version was worked out from; null when the version was given or there is none.</summary>
    public string LatestVersion { get; set; }

    public int? LifecycleId { get; set; }

    public string LifecycleName { get; set; }

    public List<ReleasePreviewPackageDto> Packages { get; set; } = new();

    /// <summary>True when the package versions depend on a channel an earlier operation gives: they are worked out when the plan is applied, and only the selections sent are listed.</summary>
    public bool PackagesFromEarlierOperation { get; set; }

    public List<ReleasePreviewProblemDto> Problems { get; set; } = new();
}

/// <summary>One package a step of the release deploys, the version it would get and why.</summary>
public class ReleasePreviewPackageDto
{
    public string StepName { get; set; }

    public string ActionName { get; set; }

    public string PackageReferenceName { get; set; }

    public string PackageId { get; set; }

    public int FeedId { get; set; }

    public string FeedName { get; set; }

    /// <summary>Empty when no version was found.</summary>
    public string Version { get; set; }

    public ReleasePackageVersionSource Source { get; set; }

    /// <summary>Why this version, as a person reads it.</summary>
    public string Reason { get; set; }
}

/// <summary>What would refuse the release, and the field it is about when there is one.</summary>
public class ReleasePreviewProblemDto
{
    public ReleasePreviewProblemKind Kind { get; set; }

    public string Field { get; set; }

    /// <summary>The step's action a package problem is about; null otherwise.</summary>
    public string ActionName { get; set; }

    public string Message { get; set; }
}

/// <summary>Where a release's version comes from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReleaseVersionSource
{
    /// <summary>The version the request gave.</summary>
    Given = 1,

    /// <summary>The channel's latest release with its last number raised by one, as the release form suggests it.</summary>
    NextAfterLatest = 2,

    /// <summary>None was given and none can be worked out: the channel has no release yet, or its latest version is not plain numbers.</summary>
    Missing = 3,

    /// <summary>An earlier operation of the plan gives it, or gives the channel it is worked out from: known when the plan is applied.</summary>
    FromEarlierOperation = 4
}

/// <summary>Where the version of a package step comes from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReleasePackageVersionSource
{
    /// <summary>The request selected it.</summary>
    Selected = 1,

    /// <summary>The step names a version of its own.</summary>
    StepDefault = 2,

    /// <summary>The highest version the step's feed holds that parses as a version and the channel's version rules allow; a pre-release only when a rule of the channel names a pre-release tag for the step.</summary>
    LatestInFeed = 3,

    /// <summary>No version was found: an AI agent's request (and a plan) is refused until one is selected; anyone else's release stores no selection for the step, as before, with a warning.</summary>
    Unresolved = 4,

    /// <summary>The step's own version is a variable expression, evaluated when it deploys: no selection is stored, as before.</summary>
    AtDeployment = 5
}

/// <summary>A reason a release cannot be created as previewed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReleasePreviewProblemKind
{
    /// <summary>No version was given and none can be worked out.</summary>
    VersionRequired = 1,

    /// <summary>The step's feed holds no version of the package that the channel's rules allow.</summary>
    PackageVersionNotFound = 2,

    /// <summary>The step's feed could not be read.</summary>
    FeedUnreachable = 3,

    /// <summary>The channel already has a release of this version.</summary>
    VersionExists = 4,

    /// <summary>A selected version breaks the channel's version rules.</summary>
    ChannelRuleViolation = 5,

    /// <summary>Any other refusal; the message says why.</summary>
    Rejected = 6,

    /// <summary>Squid builds the app, and the version has values that look private and that no person has confirmed.</summary>
    PublicValuesNotConfirmed = 7
}
