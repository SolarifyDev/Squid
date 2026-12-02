using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Create or update a machine policy.")]
[ChangeRisk(ChangeRisk.Medium)]
public class SaveMachinePolicyCommand : ICommand, ISpaceScoped
{
    public MachinePolicyDto MachinePolicy { get; set; }

    /// <summary>The policy a save with an id edits; the scope the authorization pipeline checks.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.MachinePolicy)]
    public int? EditedMachinePolicyId => MachinePolicy?.Id > 0 ? MachinePolicy.Id : null;

    int? ISpaceScoped.SpaceId => MachinePolicy?.SpaceId;
}

public class SaveMachinePolicyResponse : SquidResponse<MachinePolicyDto>
{
}
