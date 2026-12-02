using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ServerTask;

[RequiresPermission(Permission.TaskCreate)]
[MessageSummary("Resume a paused task.")]
[ChangeRisk(ChangeRisk.High)]
public class ResumeServerTaskCommand : ICommand
{
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class ResumeServerTaskResponse : SquidResponse;
