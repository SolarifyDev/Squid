using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ServerTask;

[RequiresPermission(Permission.TaskCancel)]
[MessageSummary("Cancel a running or queued task.")]
[ChangeRisk(ChangeRisk.High)]
public class CancelServerTaskCommand : ICommand
{
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class CancelServerTaskResponse : SquidResponse;
