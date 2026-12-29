using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Publishes like <see cref="PublishAppCommand"/>, with the same fields and permissions, as a run that goes on when the page is closed or Squid restarts. The run acts as whoever started it and asks for their
/// permissions again when it publishes. One run at a time per package.
/// </summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProjectCreate, UnlessNamed = nameof(ProjectId))]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[HumanOnly]
[MessageSummary("Start publishing a package as an app, to be followed as a run.")]
[ChangeRisk(ChangeRisk.High)]
public class StartAppSetupCommand : ICommand, ISpaceScoped, ITakesPersonsDecision
{
    public int? SpaceId { get; set; }

    /// <summary>The app (its project) this is a new version of; left out for a new app.</summary>
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }

    /// <summary>The name of a new app; the package id when left out. Ignored for a new version.</summary>
    public string Name { get; set; }

    /// <summary>The server a new app runs on. A new version stays on the app's own server, so it may be left out there.</summary>
    [ResourceScope(ResourceKind.Machine)]
    public int? MachineId { get; set; }

    /// <summary>With <see cref="Version"/>, a package that was uploaded. With <see cref="SourceAddress"/> only for a new app, where it may be left out: the package is named after the repository then.</summary>
    public string PackageId { get; set; }

    public string Version { get; set; }

    /// <summary>
    /// Instead of a version: the https address of a repository, or of the page of a folder in it, as copied from the browser. What it holds now is stored as a new version and published. For a new app this
    /// needs the permission to edit the space's packages. Marked as a secret because people paste addresses with a password in them; that part is dropped and never stored.
    /// </summary>
    [SecretField]
    public string SourceAddress { get; set; }

    /// <summary>
    /// Optional, for a private repository: an access token that may read it. Give it once: when the host accepts it, it is kept encrypted for this app and this repository, and used again when it is left out. It is never shown
    /// again, and <c>DELETE apps/{projectId}/source/access-token</c> removes it. One that works is replaced only by another one that works.
    /// </summary>
    [SecretField]
    public string AccessToken { get; set; }

    /// <summary>Optional, with <see cref="AccessToken"/>: its user name, for a token that belongs to one, such as a GitLab deploy token.</summary>
    [SecretField]
    public string AccessTokenUser { get; set; }

    /// <summary>Optional: the port the app listens on, when it is not the one its package declares.</summary>
    public int? ContainerPort { get; set; }

    /// <summary>Optional: the page checked before a new version replaces the running one, when it is not the one its package declares.</summary>
    public string HealthPath { get; set; }

    /// <summary>
    /// Optional: the variables the app itself runs with, where it is published to. One that is not named here keeps what it has. For a new app whoever publishes it may give them, as they become its owner;
    /// otherwise it needs the permission to edit the project's variables.
    /// </summary>
    public List<AppVariableModel> Variables { get; set; } = new();

    /// <summary>
    /// Optional: the parts the app runs as from now on, all of them; an empty list makes it one program again. Left out, it keeps those it has, or those of the version when it was published before. The port and the page of the public part
    /// are <see cref="ContainerPort"/> and <see cref="HealthPath"/>, which win when both are given.
    /// </summary>
    public List<AppPart> Parts { get; set; }

    /// <summary>Publish although the package has PreDeploy or PostDeploy scripts, which an app never runs. Without it such a package is refused, once per app, and the scripts are named.</summary>
    public bool WithoutPackageScripts { get; set; }

    /// <summary>Optional: publish only while the version's file is this one, by its SHA-256 in hexadecimal. A version can be uploaded again with another file. Left out, it is the file there is when the run is started.</summary>
    public string PackageSha256 { get; set; }

    /// <summary>
    /// Optional: the names of values that look private and that the person says may be public (see <see cref="BuildPublicValue"/>). It counts only from a person who is signed in, or in a plan a person approved, and only together
    /// with <see cref="PackageSha256"/>, the file they looked at. It is remembered for the package as long as the value stays the same.
    /// </summary>
    public List<string> ConfirmedPublicNames { get; set; } = new();

    /// <summary>
    /// Optional, for an app whose steps a person changed: one of <see cref="PublishStepsAnswers"/>. It is needed when this version would have Squid make the steps again. It does nothing for a version that was published before,
    /// which runs with the steps it had then.
    /// </summary>
    public string Steps { get; set; }

    /// <summary>With <c>replace</c>: the steps that may be lost, by the <c>stepsSha256</c> of the refusal. When they are others by now, it is asked again.</summary>
    public string StepsSha256 { get; set; }

    IReadOnlyList<string> ITakesPersonsDecision.PersonsDecisions => [.. (ConfirmedPublicNames ?? []).ConvertAll(BuildPublicValue.DecisionOf), .. PublishStepsAnswers.DecisionsOf(Steps)];
}

public class StartAppSetupResponse : SquidResponse<AppSetupDto>
{
}

/// <summary>
/// Stops a run. Before it published, the run ends at once; once its deployment runs, that deployment is cancelled, which asks for the permission to cancel tasks, and the run ends with it. A run that is over is answered as it is.
/// </summary>
[RequiresPermission(Permission.DeploymentCreate)]
[HumanOnly]
[MessageSummary("Cancel a running publish of an app.")]
[ChangeRisk(ChangeRisk.High)]
public class CancelAppSetupCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.AppSetup)]
    public int SetupId { get; set; }
}

public class CancelAppSetupResponse : SquidResponse<AppSetupDto>
{
}

/// <summary>System-triggered: takes a run as far as it goes now. Not exposed via a controller; it names a run and nothing else, and does nothing for one that is not due.</summary>
[MessageSummary("Continue a run that publishes an app.")]
[ChangeRisk(ChangeRisk.High)]
public class AdvanceAppSetupCommand : ICommand
{
    public int SetupId { get; set; }
}

public class AdvanceAppSetupResponse : SquidResponse
{
}

/// <summary>System-triggered sweep: queues the runs nobody works on any more, such as after a restart, and ends the ones that were interrupted too often. Not exposed via a controller.</summary>
[MessageSummary("Continue the runs that publish apps after a server stopped.")]
[ChangeRisk(ChangeRisk.High)]
public class SweepAppSetupsCommand : ICommand
{
}

public class SweepAppSetupsResponse : SquidResponse
{
}

/// <summary>System-triggered: deletes runs that were over long ago. What they published stays. Not exposed via a controller.</summary>
[MessageSummary("Delete old finished runs that published apps.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteFinishedAppSetupsCommand : ICommand
{
}

public class DeleteFinishedAppSetupsResponse : SquidResponse
{
}
