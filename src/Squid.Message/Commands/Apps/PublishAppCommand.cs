using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Publishes a built-in package as an app on one server the person chose, without naming an environment, a role or a port: they are worked out from the server and, for a new
/// version of an app, from where it runs now. It asks for the permissions publishing a package asks for, and for seeing the server;
/// a new version makes no project, so it does not ask for making one.
/// </summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProjectCreate, UnlessNamed = nameof(ProjectId))]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[MessageSummary("Publish a package as an app on one server: the environment, role and port are worked out.")]
[ChangeRisk(ChangeRisk.High)]
public class PublishAppCommand : ICommand, ISpaceScoped, ITakesPersonsDecision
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

    public string PackageId { get; set; }

    public string Version { get; set; }

    /// <summary>Optional: the port the app listens on, when it is not the one its package declares.</summary>
    public int? ContainerPort { get; set; }

    /// <summary>Optional: the page checked before a new version replaces the running one, when it is not the one its package declares.</summary>
    public string HealthPath { get; set; }

    /// <summary>
    /// Optional: the one folder the app writes to whose files go along to its next versions, as its path in the container, such as /app/data. Left out, it stays as it is for the app; an empty text stops keeping it, and the files
    /// of until then stay on the server.
    /// </summary>
    public string KeepFolder { get; set; }

    /// <summary>
    /// Optional: <c>postgresql</c> has Squid make a database for the app on its server, which only the app reaches. Left out, it stays as it is for the app; an empty text stops giving it to the app, and its data stays on the
    /// server. Only a person decides either.
    /// </summary>
    public string Database { get; set; }

    /// <summary>Optional: the variable the app reads the address of that database from, when it is not the one its package names. Left out, it stays as it is.</summary>
    public string DatabaseVariable { get; set; }

    /// <summary>
    /// Optional: the variables the app itself runs with, where it is published to. One that is not named here keeps what it has. For a new app whoever publishes it may give them, as they become its owner;
    /// otherwise it needs the permission to edit the project's variables.
    /// </summary>
    public List<AppVariableModel> Variables { get; set; } = new();

    /// <summary>Publish although the package has PreDeploy or PostDeploy scripts, which an app never runs. Without it such a package is refused, once per app, and the scripts are named.</summary>
    public bool WithoutPackageScripts { get; set; }

    /// <summary>Optional: publish only while the version's file is this one, by its SHA-256 in hexadecimal. A version can be uploaded again with another file.</summary>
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

    /// <summary>Optional, for a new version: the newest deployment the caller knows of. Refused when the app has a newer one, so nothing is published over what somebody else just did.</summary>
    [ResourceScopeExempt("only compared with the ids of the scoped app's own deployments; nothing is read or changed by it")]
    public int? SeenDeploymentId { get; set; }

    IReadOnlyList<string> ITakesPersonsDecision.PersonsDecisions => [.. (ConfirmedPublicNames ?? []).ConvertAll(BuildPublicValue.DecisionOf), .. PublishStepsAnswers.DecisionsOf(Steps), .. KeepFolderAnswer.DecisionsOf(KeepFolder, isNewApp: ProjectId == null), .. DatabaseAnswer.DecisionsOf(Database)];
}

public class PublishAppResponse : SquidResponse<PublishAppResponseData>
{
}

public class PublishAppResponseData
{
    public int ProjectId { get; set; }

    public int EnvironmentId { get; set; }

    public int ReleaseId { get; set; }

    public int DeploymentId { get; set; }

    public int TaskId { get; set; }
}
