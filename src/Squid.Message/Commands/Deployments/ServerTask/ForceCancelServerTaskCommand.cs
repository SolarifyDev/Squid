using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ServerTask;

[RequiresPermission(Permission.TaskCancel)]
[MessageSummary("Force a task to stop without waiting for its scripts to cancel.")]
[ChangeRisk(ChangeRisk.High)]
public class ForceCancelServerTaskCommand : ICommand
{
    [ResourceScope(ResourceKind.ServerTask)]
    public int TaskId { get; set; }
}

public class ForceCancelServerTaskResponse : SquidResponse;
