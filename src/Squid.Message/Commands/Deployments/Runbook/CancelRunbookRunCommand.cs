using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

[RequiresPermission(Permission.RunbookRun)]
[MessageSummary("Cancel a Runbook run.")]
[ChangeRisk(ChangeRisk.High)]
public sealed class CancelRunbookRunCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.RunbookRun)]
    public int RunId { get; set; }
    public int? SpaceId { get; set; }
}

public sealed class CancelRunbookRunResponse : SquidResponse;
