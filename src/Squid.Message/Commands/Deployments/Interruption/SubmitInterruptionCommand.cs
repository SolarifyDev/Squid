using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Interruption;

[RequiresPermission(Permission.InterruptionSubmit)]
[MessageSummary("Submit a response to a guided failure or manual intervention.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class SubmitInterruptionCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Interruption)]
    public int InterruptionId { get; set; }
    public Dictionary<string, string> Values { get; set; } = new();
}

public class SubmitInterruptionResponse : SquidResponse
{
}
