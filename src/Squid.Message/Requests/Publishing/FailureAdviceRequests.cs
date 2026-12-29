using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.Message.Response;

namespace Squid.Message.Requests.Publishing;

/// <summary>Shows a person the whole text that would be sent, so it asks for what sending it asks for. Sends nothing.</summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[RequiresPermission(Permission.TaskView)]
[HumanOnly]
[MessageSummary("Get what would be sent to the AI model about a failed publish, and what it answered.")]
public class GetFailureAdviceRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>The task of the app's last publish, which has to have failed.</summary>
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class GetFailureAdviceResponse : SquidResponse<FailureAdviceDto>
{
}

/// <summary>
/// System-triggered: whether whoever asked may still ask, with the permissions of <c>RequestFailureAdviceCommand</c>. Sent as that person right before anything goes to the model, and for whoever follows a question. Not exposed via
/// a controller; it answers nothing but that it was let through.
/// </summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[RequiresPermission(Permission.TaskView)]
[MessageSummary("Check that a person may still ask the AI model about a failed publish.")]
public class CheckFailureAdviceAccessRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>The task of the app's last publish, which has to have failed.</summary>
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class CheckFailureAdviceAccessResponse : SquidResponse
{
}
