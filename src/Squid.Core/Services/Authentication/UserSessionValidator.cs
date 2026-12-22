using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Services.Authentication;

public interface IUserSessionValidator : IScopedDependency
{
    /// <summary>Whether a sign-in still stands: its account exists, is not disabled and has the version the sign-in was made with. A token is valid on its own until it expires, so this is asked on every request that carries one.</summary>
    Task<bool> IsActiveAsync(int userId, int signInVersion, CancellationToken ct = default);
}

public sealed class UserSessionValidator(IRepository repository) : IUserSessionValidator
{
    public async Task<bool> IsActiveAsync(int userId, int signInVersion, CancellationToken ct = default) => await repository.QueryNoTracking<UserAccount>(u => u.Id == userId && !u.IsDisabled && u.SignInVersion == signInVersion).AnyAsync(ct).ConfigureAwait(false);
}
