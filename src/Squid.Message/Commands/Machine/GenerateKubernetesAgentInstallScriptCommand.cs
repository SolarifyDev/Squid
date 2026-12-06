using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineCreate)]
[SpaceLevelResource("generates an install script; the agent's environments are checked when it registers")]
[MessageSummary("Generate an install script for a Kubernetes agent target.")]
[ChangeRisk(ChangeRisk.High)]
public class GenerateKubernetesAgentInstallScriptCommand : ICommand, ISpaceScoped
{
    public string AgentName { get; set; }
    public string ServerUrl { get; set; }
    public string ServerCommsUrl { get; set; }
    public List<string> Environments { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public int SpaceId { get; set; } = 1;
    int? ISpaceScoped.SpaceId => SpaceId;
    public string DefaultNamespace { get; set; }
    public string ChartRef { get; set; }
    public string StorageType { get; set; }
    public string NfsServer { get; set; }
    public string NfsPath { get; set; }
    public string StorageClassName { get; set; }
}

public class GenerateKubernetesAgentInstallScriptResponse : SquidResponse<GenerateKubernetesAgentInstallScriptData>
{
}

public class GenerateKubernetesAgentInstallScriptData
{
    public string NfsCsiDriverScript { get; set; }

    /// <summary>The helm command, with the shared Kubernetes agent bootstrap API key in it: answered to the caller, never stored (an idempotent replay leaves it out).</summary>
    [SecretField]
    public string AgentInstallScript { get; set; }

    public string SubscriptionId { get; set; }
    public bool NfsCsiDriverRequired { get; set; }
}
