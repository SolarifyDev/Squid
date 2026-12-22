using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Services.Authentication;

public interface IUserSessionValidator : IScopedDependency
{
    /// <summary>Whether the account behind a sign-in exists and is not disabled. A token is valid on its own until it expires, so this is asked on every request that carries one.</summary>
    Task<bool> IsActiveAsync(int userId, CancellationToken ct = default);
}

public sealed class UserSessionValidator(IRepository repository) : IUserSessionValidator
{
    public async Task<bool> IsActiveAsync(int userId, CancellationToken ct = default) => await repository.QueryNoTracking<UserAccount>(u => u.Id == userId && !u.IsDisabled).AnyAsync(ct).ConfigureAwait(false);
}
