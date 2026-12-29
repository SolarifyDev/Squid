using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.Message.Response;

namespace Squid.Message.Commands.Publishing;

/// <summary>
/// Sends the text a person was shown about the failed publish of an app to the model an administrator set up, and answers at once; the answer is made by a server and kept. What they agree to is one receiver and one text: it is
/// refused when either is another one by now. For whoever may publish the app and may see the task, whose log the text comes from. A question that is open already, or was answered for the same text and model, is answered as it is.
/// </summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[RequiresPermission(Permission.TaskView)]
[HumanOnly]
[MessageSummary("Ask the configured AI model why publishing an app failed.")]
[ChangeRisk(ChangeRisk.High)]
public class RequestFailureAdviceCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>The task of the app's last publish, which has to have failed.</summary>
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }

    /// <summary>Where the person was told the text goes, as the advice names it.</summary>
    public string Provider { get; set; }

    public string Model { get; set; }

    /// <summary>The SHA-256 the shown text came with, in hexadecimal.</summary>
    public string TextSha256 { get; set; }
}

public class RequestFailureAdviceResponse : SquidResponse<FailureAdviceDto>
{
}

/// <summary>Stops the open question about a failed publish, whoever asked it; nothing more is sent. Without one, nothing happens. For whoever may ask.</summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[RequiresPermission(Permission.TaskView)]
[HumanOnly]
[MessageSummary("Cancel the open question to the AI model about a failed publish.")]
[ChangeRisk(ChangeRisk.Low)]
public class CancelFailureAdviceCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>The task of the app's last publish, which has to have failed.</summary>
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class CancelFailureAdviceResponse : SquidResponse<FailureAdviceDto>
{
}
