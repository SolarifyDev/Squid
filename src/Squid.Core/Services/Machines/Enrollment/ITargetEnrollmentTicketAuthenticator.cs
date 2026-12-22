using Squid.Core.Services.Account;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Machines.Enrollment;

public interface ITargetEnrollmentTicketAuthenticator : IScopedDependency
{
    /// <summary>
    /// The caller of a ticket this server signed, expired or not (the registration decides what it may still do). A ticket that enrolled its
    /// target, or was revoked, acts with its own standing, as the internal service account: its target re-registers whatever became of its
    /// creator's account, and a revoked one is refused with its reason by the registration. Any other acts as its creator, who must not be
    /// disabled. Throws for anything else.
    /// </summary>
    Task<TargetEnrollmentTicketCaller> AuthenticateAsync(string ticket, CancellationToken ct);
}

public sealed class TargetEnrollmentTicketAuthenticator(TargetEnrollmentTicketCodec codec, ITargetEnrollmentTicketUses uses, IAccountService accounts) : ITargetEnrollmentTicketAuthenticator
{
    public async Task<TargetEnrollmentTicketCaller> AuthenticateAsync(string ticket, CancellationToken ct)
    {
        var payload = codec.ReadSigned(ticket);
        var use = await uses.FindAsync(payload.Id, ct).ConfigureAwait(false);

        if (use is { MachineId: not null } or { IsRevoked: true }) return new TargetEnrollmentTicketCaller(payload, CurrentUsers.InternalUser.Id, CurrentUsers.InternalUser.Name, ActsAsTicket: true);

        var user = await accounts.GetByIdAsync(payload.UserId, ct).ConfigureAwait(false);

        if (user == null || user.IsDisabled)
            throw new TargetEnrollmentTicketInvalidException();

        return new TargetEnrollmentTicketCaller(payload, payload.UserId, user.UserName, ActsAsTicket: false);
    }
}
