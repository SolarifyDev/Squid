using Squid.Message.Commands.Machine;
using Squid.Message.Enums;

namespace Squid.Core.Services.Machines.Enrollment.Installers;

/// <summary>
/// The Kubernetes agent: its helm command (and the NFS CSI driver its built-in storage needs). The command gives the agent the subscription id
/// the ticket binds, because the agent registers again on every start of its pod, with a new certificate, under that same id.
/// </summary>
public sealed class KubernetesAgentEnrollmentInstaller(IMachineScriptService scripts) : ITargetEnrollmentInstaller
{
    public IReadOnlyCollection<CommunicationStyle> Kinds { get; } = [CommunicationStyle.KubernetesAgent];

    public bool GivesSubscriptionId => true;

    public List<TentacleInstallScript> Build(TargetEnrollmentInstall install) => scripts.BuildKubernetesAgentInstallScripts(ScriptCommand(install), install.Payload.SubscriptionId, install.Ticket);

    private static GenerateKubernetesAgentInstallScriptCommand ScriptCommand(TargetEnrollmentInstall install) => new()
    {
        AgentName = install.Payload.MachineName,
        Environments = install.EnvironmentNames,
        Tags = install.Payload.Roles,
        SpaceId = install.Payload.SpaceId,
        ServerUrl = install.Addresses.ServerUrl(),
        ServerCommsUrl = install.Addresses.ServerCommsUrl(),
        DefaultNamespace = install.Command.Namespace
    };
}
