using System.Security.Cryptography;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Server;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Machines.Enrollment;

public interface ITargetEnrollmentTicketIssuer : IScopedDependency
{
    /// <summary>
    /// A target enrollment ticket bound to the caller (user, API key, origin), the space, the kind, the environments, the roles and the name the
    /// command gives, with the install commands that carry it, and the audit event naming the caller. Registers nothing itself.
    /// </summary>
    Task<TargetEnrollmentTicketDto> IssueAsync(CreateTargetEnrollmentTicketCommand command, CancellationToken ct);
}

public sealed class TargetEnrollmentTicketIssuer(TargetEnrollmentTicketCodec codec, IEnumerable<ITargetEnrollmentInstaller> installers, IEnvironmentDataProvider environments, IServerConfigurationService server, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, IEventService events, IUnitOfWork unitOfWork, TimeProvider time = null) : ITargetEnrollmentTicketIssuer
{
    public const string PlainHttpWarning = "The server URL in the commands is plain HTTP: the ticket crosses the network in clear text. Prefer an HTTPS address (serverUrl, or ServerUrl:ExternalUrl).";

    public async Task<TargetEnrollmentTicketDto> IssueAsync(CreateTargetEnrollmentTicketCommand command, CancellationToken ct)
    {
        var installer = InstallerFor(command);
        var environmentNames = await EnvironmentNamesAsync(command, ct).ConfigureAwait(false);
        var payload = BuildPayload(command, installer);
        var ticket = codec.Issue(payload);
        var addresses = new TargetEnrollmentServerAddresses(command, server.Get());

        var scripts = installer.Build(new TargetEnrollmentInstall(command, payload, ticket, environmentNames, addresses));

        await RecordIssuedAsync(payload, ct).ConfigureAwait(false);

        return BuildDto(payload, ticket, scripts, addresses);
    }

    // The validator refuses a kind no installer serves; this is the same rule, for a caller that skipped it.
    private ITargetEnrollmentInstaller InstallerFor(CreateTargetEnrollmentTicketCommand command) => installers.FirstOrDefault(i => i.Kinds.Contains(command.Kind)) ?? throw new TargetEnrollmentOutsideTicketException("kind");

    // Every bound environment must be of the ticket's space; the install commands name them, as the registration will.
    private async Task<List<string>> EnvironmentNamesAsync(CreateTargetEnrollmentTicketCommand command, CancellationToken ct)
    {
        var ids = command.EnvironmentIds.Distinct().ToList();
        var found = await environments.GetEnvironmentsByIdsAsync(ids, ct).ConfigureAwait(false);
        var inSpace = found.Where(e => e.SpaceId == command.SpaceId).ToList();

        if (inSpace.Count != ids.Count)
            throw new ReferencesOutsideSpaceException(command.SpaceId, ResourceKind.Environment, ids.Except(inSpace.Select(e => e.Id)).ToList());

        return ids.Select(id => inSpace.Single(e => e.Id == id).Name).ToList();
    }

    private TargetEnrollmentTicketPayload BuildPayload(CreateTargetEnrollmentTicketCommand command, ITargetEnrollmentInstaller installer)
    {
        var caller = provenance.Current;
        var lifetime = TimeSpan.FromMinutes(command.ExpiresInMinutes ?? CreateTargetEnrollmentTicketCommand.DefaultExpiresInMinutes);

        return new TargetEnrollmentTicketPayload
        {
            Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            UserId = currentUser.Id ?? throw new TargetEnrollmentTicketInvalidException(),
            ApiKeyId = caller.ApiKeyId,
            Origin = caller.Origin,
            SpaceId = command.SpaceId,
            Kind = command.Kind,
            EnvironmentIds = command.EnvironmentIds.Distinct().ToList(),
            Roles = (command.Roles ?? []).Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            MachineName = string.IsNullOrWhiteSpace(command.Name) ? null : command.Name.Trim(),
            SubscriptionId = installer.GivesSubscriptionId ? Guid.NewGuid().ToString("N") : null,
            ListeningHostName = command.Kind == CommunicationStyle.TentacleListening && !string.IsNullOrWhiteSpace(command.ListeningHostName) ? command.ListeningHostName.Trim() : null,
            ExpiresAt = (time ?? TimeProvider.System).GetUtcNow().Add(lifetime).ToUnixTimeSeconds()
        };
    }

    private async Task RecordIssuedAsync(TargetEnrollmentTicketPayload payload, CancellationToken ct)
    {
        await events.RecordAsync(new RecordEventRequest { Category = EventCategory.TargetEnrollmentTicketIssued, SpaceId = payload.SpaceId, References = TargetEnrollmentEvents.References(payload) }, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static TargetEnrollmentTicketDto BuildDto(TargetEnrollmentTicketPayload payload, string ticket, List<TentacleInstallScript> scripts, TargetEnrollmentServerAddresses addresses) => new()
    {
        TicketId = payload.Id,
        Kind = payload.Kind,
        SpaceId = payload.SpaceId,
        EnvironmentIds = payload.EnvironmentIds,
        Roles = payload.Roles,
        Name = payload.MachineName,
        ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt),
        ServerThumbprint = addresses.ServerThumbprint,
        Ticket = ticket,
        InstallCommands = scripts.Select(AsEnrollmentCommand).ToList(),
        Warning = addresses.ServerUrl().StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? PlainHttpWarning : null
    };

    // The installers build the legacy script shape; an enrollment command is its own type, delivered to an AI agent where a bootstrap script is masked.
    private static EnrollmentInstallCommand AsEnrollmentCommand(TentacleInstallScript script) => new() { Id = script.Id, Label = script.Label, OperatingSystem = script.OperatingSystem, InstallationMethod = script.InstallationMethod, ScriptType = script.ScriptType, Content = script.Content, IsRecommended = script.IsRecommended };
}

/// <summary>The audit references every enrollment event carries: the ticket by id (never itself), what it binds, and who issued it through what.</summary>
public static class TargetEnrollmentEvents
{
    private const int FingerprintLength = 12;

    public static TargetEnrollmentEventReferences References(TargetEnrollmentTicketPayload payload, int? machineId = null) => new()
    {
        TicketId = payload.Id,
        Kind = payload.Kind.ToString(),
        EnvironmentIds = payload.EnvironmentIds,
        Roles = payload.Roles,
        MachineName = payload.MachineName,
        ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt),
        IssuedByUserId = payload.UserId,
        IssuedByApiKeyId = payload.ApiKeyId,
        IssuedThrough = payload.Origin.ToString(),
        MachineId = machineId
    };

    /// <summary>The first characters of a certificate thumbprint, enough to tell two apart in the history.</summary>
    public static string Fingerprint(string thumbprint) => string.IsNullOrEmpty(thumbprint) ? string.Empty : thumbprint[..Math.Min(FingerprintLength, thumbprint.Length)];
}
