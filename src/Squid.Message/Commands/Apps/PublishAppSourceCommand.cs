using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Publishes one commit of the repository an app was last published from, as a new version of it, with the access token Squid keeps when it has one. The address, branch, folder and token are the app's own; a person sets them on the
/// app's page. It answers once the deployment is queued. Unlike a run it repairs nothing and asks nothing: what only a person may answer is refused, with what they have to do.
/// </summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[MessageSummary("Publish a commit of the app's own repository as a new version of the app.")]
[ChangeRisk(ChangeRisk.High)]
public class PublishAppSourceCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>The full id of the commit to publish. A preview without it says which commit the repository is at now. When the repository has moved on, nothing is stored or published, and the refusal names the new commit.</summary>
    public string SeenCommit { get; set; }
}

public class PublishAppSourceResponse : SquidResponse<PublishAppSourceResponseData>
{
}

public class PublishAppSourceResponseData
{
    public int ProjectId { get; set; }

    public int EnvironmentId { get; set; }

    public int ReleaseId { get; set; }

    public int DeploymentId { get; set; }

    public int? TaskId { get; set; }

    public string Version { get; set; }

    public string Commit { get; set; }

    /// <summary>The app's newest deployment is of this commit already and did not fail, so nothing was deployed; it is the one answered.</summary>
    public bool AlreadyPublished { get; set; }
}
