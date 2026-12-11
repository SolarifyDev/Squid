using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Security;
using Squid.Message.Models.Deployments.ExternalFeed;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.ExternalFeeds;

public interface IExternalFeedDataProvider : IScopedDependency
{
    Task AddExternalFeedAsync(Persistence.Entities.Deployments.ExternalFeed externalFeed, bool forceSave = true, CancellationToken cancellationToken = default);

    Task UpdateExternalFeedAsync(Persistence.Entities.Deployments.ExternalFeed externalFeed, bool forceSave = true, CancellationToken cancellationToken = default);

    Task DeleteExternalFeedsAsync(List<Persistence.Entities.Deployments.ExternalFeed> externalFeeds, bool forceSave = true, CancellationToken cancellationToken = default);

    Task<(int count, List<Persistence.Entities.Deployments.ExternalFeed>)> GetExternalFeedPagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);

    /// <summary>One page of the space's feeds ordered by id, with how many there are whatever the page.</summary>
    Task<PagedResult<Persistence.Entities.Deployments.ExternalFeed>> GetExternalFeedPageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default);

    Task<List<Persistence.Entities.Deployments.ExternalFeed>> GetExternalFeedsByIdsAsync(List<int> ids, CancellationToken cancellationToken);

    Task<Persistence.Entities.Deployments.ExternalFeed> GetFeedByIdAsync(int feedId, CancellationToken cancellationToken = default);

    /// <summary>Username and whether a password is stored, per feed; passwords are never read.</summary>
    Task<List<ExternalFeedCredentialSlot>> GetCredentialSlotsAsync(IReadOnlyCollection<int> feedIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compare-and-set: stores the credentials (password protected at rest) only while the feed has no password and its username is
    /// empty or already <paramref name="username"/>. Returns the rows written (0 or 1).
    /// </summary>
    Task<int> SetCredentialsIfEmptyAsync(int feedId, string username, string password, CancellationToken cancellationToken = default);
}

/// <summary>
/// Owns at-rest protection of <see cref="Persistence.Entities.Deployments.ExternalFeed.Password"/>
/// — the package-feed credential, previously persisted in cleartext. The single seam every feed
/// read and write funnels through (deploy-pipeline package fetch, Helm/K8s registry auth, the
/// feed service), so encrypting here covers every consumer transparently — same pattern as
/// <c>DeploymentAccountDataProvider</c> / <c>VariableDataProvider</c>.
///
/// <para>Read-both / non-breaking: <see cref="IVariableEncryptionService.EncryptAsync"/> always
/// emits the <c>SQUID_ENCRYPTED_V2:</c> envelope; <c>DecryptAsync</c> returns any value lacking
/// that prefix verbatim, so pre-existing plaintext rows still load and upgrade lazily on next save.
/// Reads use the repository's AsNoTracking query (<c>QueryNoTracking</c>) so decrypting the
/// in-memory entity can never be flushed back to the DB as plaintext by a later shared-scope
/// SaveChanges.</para>
/// </summary>
public class ExternalFeedDataProvider(IUnitOfWork unitOfWork, IRepository repository, IAtRestSecretProtector protector, IScopedDbGate dbGate = null) : IExternalFeedDataProvider
{
    // Parallel steps read feeds through this scope's shared DbContext, so the reads below go through the gate.
    private readonly IScopedDbGate _dbGate = dbGate ?? new ScopedDbGate();

    // The V2 envelope derives its key from a random per-payload salt, so the legacy KDF-scope
    // argument (a V1-only deterministic-salt input) is irrelevant for feeds, which only write V2.
    private const int PasswordKdfScope = 0;

    public async Task AddExternalFeedAsync(Persistence.Entities.Deployments.ExternalFeed externalFeed, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        EncryptPassword(externalFeed);

        await repository.InsertAsync(externalFeed, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateExternalFeedAsync(Persistence.Entities.Deployments.ExternalFeed externalFeed, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        EncryptPassword(externalFeed);

        await repository.UpdateAsync(externalFeed, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteExternalFeedsAsync(List<Persistence.Entities.Deployments.ExternalFeed> externalFeeds, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.DeleteAllAsync(externalFeeds, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<(int count, List<Persistence.Entities.Deployments.ExternalFeed>)> GetExternalFeedPagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = BuildListQuery(spaceId);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        if (pageIndex.HasValue && pageSize.HasValue)
            query = query.Skip((pageIndex.Value - 1) * pageSize.Value).Take(pageSize.Value);

        var feeds = await query.ToListAsync(cancellationToken).ConfigureAwait(false);

        return (count, await DecryptPasswordsAsync(feeds).ConfigureAwait(false));
    }

    public async Task<PagedResult<Persistence.Entities.Deployments.ExternalFeed>> GetExternalFeedPageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = BuildListQuery(spaceId);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var feeds = await query.OrderBy(f => f.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<Persistence.Entities.Deployments.ExternalFeed> { Items = await DecryptPasswordsAsync(feeds).ConfigureAwait(false), TotalCount = totalCount };
    }

    // The space filter every feed list shares; each list adds only its own ordering and paging.
    private IQueryable<Persistence.Entities.Deployments.ExternalFeed> BuildListQuery(int? spaceId)
    {
        var query = repository.QueryNoTracking<Persistence.Entities.Deployments.ExternalFeed>();

        if (spaceId.HasValue)
            query = query.Where(f => f.SpaceId == spaceId.Value);

        return query;
    }

    public async Task<List<Persistence.Entities.Deployments.ExternalFeed>> GetExternalFeedsByIdsAsync(List<int> ids, CancellationToken cancellationToken)
    {
        var feeds = await _dbGate.RunAsync(() => repository.QueryNoTracking<Persistence.Entities.Deployments.ExternalFeed>()
            .Where(f => ids.Contains(f.Id))
            .ToListAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

        return await DecryptPasswordsAsync(feeds).ConfigureAwait(false);
    }

    public async Task<Persistence.Entities.Deployments.ExternalFeed> GetFeedByIdAsync(int feedId, CancellationToken cancellationToken = default)
    {
        // QueryNoTracking so the decrypt below mutates a DETACHED entity — a tracked entity would
        // be detected as Modified and a later in-scope SaveChanges would flush plaintext back.
        var feed = await _dbGate.RunAsync(() => repository.QueryNoTracking<Persistence.Entities.Deployments.ExternalFeed>(f => f.Id == feedId)
            .FirstOrDefaultAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

        return await DecryptPasswordAsync(feed).ConfigureAwait(false);
    }

    public async Task<List<ExternalFeedCredentialSlot>> GetCredentialSlotsAsync(IReadOnlyCollection<int> feedIds, CancellationToken cancellationToken = default)
    {
        if (feedIds == null || feedIds.Count == 0) return [];

        var ids = feedIds.Distinct().ToList();

        return await repository.QueryNoTracking<Persistence.Entities.Deployments.ExternalFeed>(f => ids.Contains(f.Id))
            .Select(f => new ExternalFeedCredentialSlot(f.Id, f.Username, f.Password != null && f.Password != ""))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static readonly EncryptionContext PasswordContext = new(EncryptionPurposes.FeedPassword, PasswordKdfScope);

    public Task<int> SetCredentialsIfEmptyAsync(int feedId, string username, string password, CancellationToken cancellationToken = default)
    {
        var protectedPassword = protector.Protect(password, PasswordContext);
        var fileUsername = string.IsNullOrEmpty(username) ? null : username;

        return repository.Database.ExecuteSqlInterpolatedAsync($"UPDATE external_feed SET username = COALESCE({fileUsername}, username), password = {protectedPassword}, last_modified_date = now() WHERE id = {feedId} AND (password IS NULL OR password = '') AND (username IS NULL OR username = '' OR username = {fileUsername})", cancellationToken);
    }

    // Protect is idempotent (null/empty/already-encrypted passes through), so a re-save never double-wraps.
    private void EncryptPassword(Persistence.Entities.Deployments.ExternalFeed feed)
    {
        if (feed == null) return;

        feed.Password = protector.Protect(feed.Password, PasswordContext);
    }

    private async Task<Persistence.Entities.Deployments.ExternalFeed> DecryptPasswordAsync(Persistence.Entities.Deployments.ExternalFeed feed)
    {
        if (feed == null || string.IsNullOrEmpty(feed.Password)) return feed;

        // Read-both: a plaintext (unprefixed) value is returned verbatim by Unprotect.
        feed.Password = await protector.UnprotectAsync(feed.Password, PasswordContext).ConfigureAwait(false);

        return feed;
    }

    private async Task<List<Persistence.Entities.Deployments.ExternalFeed>> DecryptPasswordsAsync(List<Persistence.Entities.Deployments.ExternalFeed> feeds)
    {
        foreach (var feed in feeds)
            await DecryptPasswordAsync(feed).ConfigureAwait(false);

        return feeds;
    }
}
