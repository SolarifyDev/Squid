using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

[RequiresPermission(Permission.RunbookRun)]
public sealed class CancelRunbookRunCommand : ICommand, ISpaceScoped
{
    [ResourceScopeExempt("The handler authorizes the persisted Runbook run and its task.")]
    public int RunId { get; set; }
    public int? SpaceId { get; set; }
}

public sealed class CancelRunbookRunResponse : SquidResponse;
