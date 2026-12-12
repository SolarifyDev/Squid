using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Security;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Account;

public interface IDeploymentAccountDataProvider : IScopedDependency
{
    Task<DeploymentAccount> GetAccountByIdAsync(int accountId, CancellationToken cancellationToken = default);
    Task<DeploymentAccount> AddAccountAsync(DeploymentAccount account, bool forceSave = true, CancellationToken cancellationToken = default);
    Task UpdateAccountAsync(DeploymentAccount account, bool forceSave = true, CancellationToken cancellationToken = default);
    Task DeleteAccountsAsync(List<DeploymentAccount> accounts, bool forceSave = true, CancellationToken cancellationToken = default);
    Task<List<DeploymentAccount>> GetAccountsByIdsAsync(List<int> ids, CancellationToken cancellationToken = default);
    Task<List<DeploymentAccount>> GetAccountsBySpaceIdAsync(int spaceId, CancellationToken cancellationToken = default);
    Task<(int count, List<DeploymentAccount>)> GetAccountPagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);
    Task<PagedResult<DeploymentAccount>> GetAccountPageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default);
}

/// <summary>
/// Owns at-rest protection of <see cref="DeploymentAccount.Credentials"/> — the most
/// sensitive secret store in the system (every account type's token / password / cloud
/// secret / SSH private key). This is the single seam every account read and write
/// funnels through, so encrypting here covers the deploy pipeline, the OpenClaw paths,
/// and the account service transparently — mirroring how <c>VariableDataProvider</c>
/// protects the <c>Variable</c> table.
///
/// <para>Read-both / non-breaking: <see cref="IVariableEncryptionService.Encrypt"/>
/// always emits the configured modern envelope (V2 by default, V3 when enabled); <c>Decrypt</c> returns any
/// value lacking an envelope prefix verbatim, so pre-existing plaintext rows still load and
/// upgrade naturally on the next save. Reads use the repository's AsNoTracking query so
/// decrypting the in-memory entity can never be flushed back to the DB as plaintext.</para>
/// </summary>
public class DeploymentAccountDataProvider(IRepository repository, IUnitOfWork unitOfWork, IAtRestSecretProtector protector, IScopedDbGate dbGate = null) : IDeploymentAccountDataProvider
{
    // Parallel targets load their account through this scope's shared DbContext, so that read goes through the gate.
    private readonly IScopedDbGate _dbGate = dbGate ?? new ScopedDbGate();

    // Scope 0 with a domain-specific Purpose: V2 ignores scope, while V3 binds (Purpose, ScopeId) into HKDF info and AAD.
    private const int CredentialsKdfScope = 0;

    public async Task<DeploymentAccount> GetAccountByIdAsync(int accountId, CancellationToken cancellationToken = default)
    {
        // QueryNoTracking so the decrypt below mutates a DETACHED entity — a tracked entity
        // would be detected as Modified and a later in-scope SaveChanges (the deploy pipeline
        // shares one DbContext across phases) would flush the plaintext back to the column.
        var account = await _dbGate.RunAsync(() => repository.QueryNoTracking<DeploymentAccount>(a => a.Id == accountId)
            .FirstOrDefaultAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

        return await DecryptCredentialsAsync(account).ConfigureAwait(false);
    }

    public async Task<DeploymentAccount> AddAccountAsync(DeploymentAccount account, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        EncryptCredentials(account);

        await repository.InsertAsync(account, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return account;
    }

    public async Task UpdateAccountAsync(DeploymentAccount account, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        EncryptCredentials(account);

        await repository.UpdateAsync(account, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAccountsAsync(List<DeploymentAccount> accounts, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.DeleteAllAsync(accounts, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<DeploymentAccount>> GetAccountsByIdsAsync(List<int> ids, CancellationToken cancellationToken = default)
    {
        var accounts = await repository.QueryNoTracking<DeploymentAccount>()
            .Where(a => ids.Contains(a.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return await DecryptCredentialsAsync(accounts).ConfigureAwait(false);
    }

    public async Task<List<DeploymentAccount>> GetAccountsBySpaceIdAsync(int spaceId, CancellationToken cancellationToken = default)
    {
        var accounts = await repository.QueryNoTracking<DeploymentAccount>()
            .Where(a => a.SpaceId == spaceId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return await DecryptCredentialsAsync(accounts).ConfigureAwait(false);
    }

    public async Task<(int count, List<DeploymentAccount>)> GetAccountPagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = BuildListQuery(spaceId);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        if (pageIndex.HasValue && pageSize.HasValue)
            query = query.Skip((pageIndex.Value - 1) * pageSize.Value).Take(pageSize.Value);

        var accounts = await query.ToListAsync(cancellationToken).ConfigureAwait(false);

        return (count, await DecryptCredentialsAsync(accounts).ConfigureAwait(false));
    }

    public async Task<PagedResult<DeploymentAccount>> GetAccountPageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = BuildListQuery(spaceId);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var accounts = await query.OrderBy(a => a.Name).ThenBy(a => a.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<DeploymentAccount> { Items = await DecryptCredentialsAsync(accounts).ConfigureAwait(false), TotalCount = totalCount };
    }

    // The space filter every account list shares; each list adds only its own ordering and paging.
    private IQueryable<DeploymentAccount> BuildListQuery(int? spaceId)
    {
        var query = repository.QueryNoTracking<DeploymentAccount>();

        if (spaceId.HasValue)
            query = query.Where(a => a.SpaceId == spaceId.Value);

        return query;
    }

    internal static readonly EncryptionContext CredentialsContext = new(EncryptionPurposes.AccountCredentials, CredentialsKdfScope);

    // Protect is idempotent (null/empty/already-encrypted passes through), so a re-save never double-wraps.
    private void EncryptCredentials(DeploymentAccount account)
    {
        if (account == null) return;

        account.Credentials = protector.Protect(account.Credentials, CredentialsContext);
    }

    private async Task<DeploymentAccount> DecryptCredentialsAsync(DeploymentAccount account)
    {
        if (account == null || string.IsNullOrEmpty(account.Credentials)) return account;

        // Read-both: a plaintext (unprefixed) value is returned verbatim by Unprotect.
        account.Credentials = await protector.UnprotectAsync(account.Credentials, CredentialsContext).ConfigureAwait(false);

        return account;
    }

    private async Task<List<DeploymentAccount>> DecryptCredentialsAsync(List<DeploymentAccount> accounts)
    {
        foreach (var account in accounts)
            await DecryptCredentialsAsync(account).ConfigureAwait(false);

        return accounts;
    }
}
