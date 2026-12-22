using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

/// <summary>
/// Issues a target enrollment ticket and the install commands that carry it in place of the shared bootstrap key. The ticket is signed, bound to
/// the caller, the space, the kind of target, its environments, its roles and (when given) its name, and authorizes nothing but that one target's
/// own registration: once, before it expires (default 30 minutes, at most 60). The target it enrolled may present it again when it registers on
/// a restart (until the ticket is revoked); any other registration is refused. High risk: the target it attaches receives deployments and their
/// secrets, so a person confirms it.
/// </summary>
[RequiresPermission(Permission.MachineCreate)]
[MessageSummary("Get install commands carrying a one-time ticket that registers one new target.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateTargetEnrollmentTicketCommand : ICommand, ISpaceScoped
{
    public const int DefaultExpiresInMinutes = 30;

    public const int MaxExpiresInMinutes = 60;

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    /// <summary>The kind of target: TentaclePolling, TentacleListening or KubernetesAgent.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CommunicationStyle Kind { get; set; }

    /// <summary>The environments the target joins; the registration must name exactly these.</summary>
    [ResourceScope(ResourceKind.Environment)]
    public List<int> EnvironmentIds { get; set; } = [];

    /// <summary>The target tags (roles) it gets; the registration must name exactly these.</summary>
    public List<string> Roles { get; set; } = [];

    /// <summary>Optional: the target's name, which the registration must then use.</summary>
    public string Name { get; set; }

    /// <summary>How long the ticket can enroll a target: 30 minutes when left out, at most 60.</summary>
    public int? ExpiresInMinutes { get; set; }

    /// <summary>Tentacle only: Linux or Windows for that system's commands only; all of them when left out.</summary>
    public string OperatingSystem { get; set; }

    /// <summary>Optional: the address the target reaches Squid at; the server's configured external URL when left out.</summary>
    public string ServerUrl { get; set; }

    /// <summary>Optional, polling targets: the address the target polls; the server's configured polling URL when left out.</summary>
    public string ServerCommsUrl { get; set; }

    /// <summary>Listening Tentacle: the host name Squid connects to; the registration's address must then name this host.</summary>
    public string ListeningHostName { get; set; }

    /// <summary>Listening Tentacle: the port Squid connects to; 10933 when left out.</summary>
    public int? ListeningPort { get; set; }

    /// <summary>Kubernetes agent: the namespace its deployments use by default.</summary>
    public string Namespace { get; set; }
}

public class CreateTargetEnrollmentTicketResponse : SquidResponse<TargetEnrollmentTicketDto>
{
}

public class TargetEnrollmentTicketDto
{
    /// <summary>The ticket's id (not the ticket): it names the ticket in the audit history.</summary>
    public string TicketId { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CommunicationStyle Kind { get; set; }

    public int SpaceId { get; set; }

    public List<int> EnvironmentIds { get; set; } = [];

    public List<string> Roles { get; set; } = [];

    public string Name { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public string ServerThumbprint { get; set; }

    /// <summary>
    /// The ticket itself, for an installer run by hand (as its API key): answered to the caller, an AI agent included (it runs the command or
    /// hands it to the person), never stored or logged.
    /// </summary>
    [SecretField, DeliveredToCaller]
    public string Ticket { get; set; }

    /// <summary>Ready commands, one per install method, each carrying the ticket (their content is secret like the ticket, and delivered like it).</summary>
    public List<EnrollmentInstallCommand> InstallCommands { get; set; } = [];

    /// <summary>Set when an address in the commands may not reach Squid as the target sees it; null otherwise.</summary>
    public string Warning { get; set; }
}

/// <summary>
/// One ready command of an enrollment ticket, shaped as a <see cref="TentacleInstallScript"/>. Its content carries the one-time, narrowly bound
/// ticket, so it is delivered to the caller, an AI agent included, to run or hand over; a <see cref="TentacleInstallScript"/> of the legacy
/// install-script commands carries the shared, long-lived bootstrap key and stays masked for an AI agent. A type of its own, so each keeps its rule.
/// </summary>
public class EnrollmentInstallCommand
{
    public string Id { get; set; }
    public string Label { get; set; }
    public string OperatingSystem { get; set; }
    public string InstallationMethod { get; set; }
    public string ScriptType { get; set; }

    /// <summary>The command, with the enrollment ticket in it: answered to the caller, never stored (an idempotent replay leaves it out).</summary>
    [SecretField, DeliveredToCaller]
    public string Content { get; set; }

    public bool IsRecommended { get; set; }
}
