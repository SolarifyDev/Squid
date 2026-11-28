using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ServerTask;

[RequiresPermission(Permission.TaskCancel)]
public class ForceCancelServerTaskCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public int TaskId { get; set; }
}

public class ForceCancelServerTaskResponse : SquidResponse;
