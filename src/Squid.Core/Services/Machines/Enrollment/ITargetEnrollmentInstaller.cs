using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Machines.Enrollment;

/// <summary>
/// Builds the install commands of the kinds of target it serves, from the existing install-script builders, with the enrollment ticket where they
/// put the shared bootstrap key. The kinds a ticket can be issued for are exactly the kinds some installer serves; each must be the
/// <see cref="Squid.Message.Contracts.IEnrollableRegistration.Style"/> of a registration (a guard test holds both lists equal).
/// </summary>
public interface ITargetEnrollmentInstaller : IScopedDependency
{
    IReadOnlyCollection<CommunicationStyle> Kinds { get; }

    /// <summary>Whether its commands give the agent a subscription id the server made: the ticket then binds it, and the registration must send it.</summary>
    bool GivesSubscriptionId { get; }

    List<TentacleInstallScript> Build(TargetEnrollmentInstall install);
}

/// <summary>What an installer builds from: the request, the ticket's payload and the ticket itself, the bound environments' names, and the server's addresses.</summary>
public sealed record TargetEnrollmentInstall(CreateTargetEnrollmentTicketCommand Command, TargetEnrollmentTicketPayload Payload, string Ticket, List<string> EnvironmentNames, TargetEnrollmentServerAddresses Addresses);
