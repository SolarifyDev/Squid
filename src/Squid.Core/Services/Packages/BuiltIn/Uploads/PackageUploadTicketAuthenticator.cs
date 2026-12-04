using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

public interface IPackageUploadTicketAuthenticator : IScopedDependency
{
    /// <summary>
    /// The caller of a ticket this server signed (expired or not: the upload says so itself), while that caller could still call: the user is
    /// not disabled and the API key the ticket was issued to is still enabled, unexpired and the user's. Throws for anything else.
    /// </summary>
    Task<PackageUploadTicketCaller> AuthenticateAsync(string ticket, CancellationToken ct);
}

public sealed class PackageUploadTicketAuthenticator(PackageUploadTicketCodec codec, IAccountService accounts, IRepository repository, TimeProvider time = null) : IPackageUploadTicketAuthenticator
{
    public async Task<PackageUploadTicketCaller> AuthenticateAsync(string ticket, CancellationToken ct)
    {
        var payload = codec.ReadSigned(ticket);
        var user = await accounts.GetByIdAsync(payload.UserId, ct).ConfigureAwait(false);

        if (user == null || user.IsDisabled)
            throw new PackageUploadTicketInvalidException();

        await EnsureKeyStillValidAsync(payload, ct).ConfigureAwait(false);

        return new PackageUploadTicketCaller(payload, user.UserName);
    }

    // A session's ticket has no key; a key's ticket dies with the key (revoked, disabled, expired).
    private async Task EnsureKeyStillValidAsync(PackageUploadTicketPayload payload, CancellationToken ct)
    {
        if (payload.ApiKeyId is not { } keyId) return;

        var key = await repository.QueryNoTracking<UserAccountApiKey>(k => k.Id == keyId && k.UserAccountId == payload.UserId && !k.IsDisabled).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (key == null || ApiKeyExpiry.IsExpired(key.ExpiresAt, (time ?? TimeProvider.System).GetUtcNow()))
            throw new PackageUploadTicketInvalidException();
    }
}
