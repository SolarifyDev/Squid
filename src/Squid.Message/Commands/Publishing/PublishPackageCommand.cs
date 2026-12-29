using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.Message.Response;

namespace Squid.Message.Commands.Publishing;

/// <summary>
/// Publishes a built-in package as an app: picks a recipe, creates (or reuses) the project and its deployment process, creates the release for this version and
/// starts the deployment. Every permission the separate steps need (ReleaseEdit is for refreshing the variables of a release that already exists for this version) is required up front, so a person who cannot do one of them is refused before anything is written.
/// </summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.ProjectCreate)]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[MessageSummary("Publish a built-in package as an app: create its project and release, then deploy it.")]
[ChangeRisk(ChangeRisk.High)]
public class PublishPackageCommand : ICommand, ISpaceScoped, ITakesPersonsDecision
{
    public int? SpaceId { get; set; }

    public string PackageId { get; set; }

    public string Version { get; set; }

    /// <summary>Optional: the recipe to use. Without it, the recipe <c>squid.yaml</c> names, else the best fit.</summary>
    public string RecipeKind { get; set; }

    /// <summary>Optional: the name of the project when it is created; the package id when absent. Ignored once the package has its project.</summary>
    public string ProjectName { get; set; }

    [ResourceScope(ResourceKind.Environment)]
    public int EnvironmentId { get; set; }

    public List<string> TargetRoles { get; set; } = new();

    /// <summary>The values the chosen recipe asked for, by input name (the static-site and Dockerfile recipes ask for <c>hostPort</c>, the Kubernetes one for <c>image</c>), kept for the environment being published to.</summary>
    public Dictionary<string, string> Inputs { get; set; } = new();

    /// <summary>
    /// Optional: the variables the app itself runs with, for the environment being published to. One that is not named here keeps what it has. Changing one needs the permission to edit the project's variables.
    /// </summary>
    public List<AppVariableModel> Variables { get; set; } = new();

    /// <summary>
    /// Optional: the programs the app runs as, when it is more than one. Left out, the app keeps the parts it has; an empty list makes it one program again. All parts are published together, as one version. Only a recipe that can run parts takes them.
    /// </summary>
    public List<AppPart> Parts { get; set; }

    /// <summary>
    /// Optional: a Dockerfile for the app, when its project has none. Left out, the app keeps the one it has; an empty text takes it away. It is checked, kept with the app and used from this version on. A Dockerfile the project
    /// brings itself is always used instead. An app of several parts takes none.
    /// </summary>
    [NotLogged(WithSha256 = true)]
    public string Dockerfile { get; set; }

    /// <summary>
    /// Optional, for an app Squid builds without a Dockerfile of the project: build its image anew, although this version was built from the same files before. Without it a version that comes back uses the image it had, as long as that is kept.
    /// It counts for this publish only. Any other app is refused.
    /// </summary>
    public bool BuildAgain { get; set; }

    /// <summary>
    /// Optional: publish although the package has PreDeploy or PostDeploy scripts, which an app never runs. Without it, the first publish that would leave them out is refused and names them; later ones are not.
    /// </summary>
    public bool WithoutPackageScripts { get; set; }

    /// <summary>Optional: used only when the project is created; the space's first project group when absent.</summary>
    [ResourceScope(ResourceKind.ProjectGroup)]
    public int? ProjectGroupId { get; set; }

    /// <summary>Optional: used only when the project is created; the space's first lifecycle that lists the environment when absent.</summary>
    [ResourceScope(ResourceKind.Lifecycle)]
    public int? LifecycleId { get; set; }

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

    IReadOnlyList<string> ITakesPersonsDecision.PersonsDecisions => [.. (ConfirmedPublicNames ?? []).ConvertAll(BuildPublicValue.DecisionOf), .. PublishStepsAnswers.DecisionsOf(Steps)];
}

public class PublishPackageResponse : SquidResponse<PublishPackageResponseData>
{
}

public class PublishPackageResponseData
{
    public int ProjectId { get; set; }

    public bool ProjectCreated { get; set; }

    public bool ProcessUpdated { get; set; }

    public string RecipeKind { get; set; }

    public int ReleaseId { get; set; }

    public int DeploymentId { get; set; }

    public int TaskId { get; set; }
}
