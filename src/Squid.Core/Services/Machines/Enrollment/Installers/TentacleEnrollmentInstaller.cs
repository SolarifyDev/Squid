using Squid.Message.Commands.Machine;
using Squid.Message.Enums;

namespace Squid.Core.Services.Machines.Enrollment.Installers;

/// <summary>Polling and listening Tentacles: every Tentacle install script (binary, Docker, Windows), filtered by operating system as the legacy generator filters them.</summary>
public sealed class TentacleEnrollmentInstaller(IMachineScriptService scripts) : ITargetEnrollmentInstaller
{
    private const int DefaultListeningPort = 10933;

    public IReadOnlyCollection<CommunicationStyle> Kinds { get; } = [CommunicationStyle.TentaclePolling, CommunicationStyle.TentacleListening];

    public bool GivesSubscriptionId => false;

    public List<TentacleInstallScript> Build(TargetEnrollmentInstall install) => scripts.BuildTentacleInstallScripts(ScriptCommand(install), install.Ticket);

    private static GenerateTentacleInstallScriptCommand ScriptCommand(TargetEnrollmentInstall install)
    {
        var listening = install.Payload.Kind == CommunicationStyle.TentacleListening;
        var command = install.Command;

        return new GenerateTentacleInstallScriptCommand
        {
            MachineName = install.Payload.MachineName,
            Environments = install.EnvironmentNames,
            Tags = install.Payload.Roles,
            SpaceId = install.Payload.SpaceId,
            ServerUrl = install.Addresses.ServerUrl(),
            ServerCommsUrl = listening ? null : install.Addresses.ServerCommsUrl(),
            CommunicationMode = listening ? "Listening" : "Polling",
            ListeningHostName = command.ListeningHostName,
            ListeningPort = command.ListeningPort ?? DefaultListeningPort,
            OperatingSystem = command.OperatingSystem
        };
    }
}
