using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Generate an upgrade script for a Kubernetes agent target.")]
[ChangeRisk(ChangeRisk.High)]
public class GenerateKubernetesAgentUpgradeScriptCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Machine)]
    public int MachineId { get; set; }
}

public class GenerateKubernetesAgentUpgradeScriptResponse : SquidResponse<GenerateKubernetesAgentUpgradeScriptData>
{
}

public class GenerateKubernetesAgentUpgradeScriptData
{
    public int MachineId { get; set; }
    public string CurrentVersion { get; set; }
    public string LatestVersion { get; set; }
    public bool NeedsUpgrade { get; set; }
    public string ReleaseName { get; set; }
    public string HelmNamespace { get; set; }
    public string ChartRef { get; set; }
    public string UpgradeScript { get; set; }
}
