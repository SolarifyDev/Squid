using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Packages.BuiltIn;

namespace Squid.Core.Services.Deployments.Release;

public interface IReleaseSelectedPackageDataProvider : IScopedDependency
{
    Task InsertAllAsync(IEnumerable<ReleaseSelectedPackage> packages, CancellationToken ct = default);
    Task<List<ReleaseSelectedPackage>> GetByReleaseIdAsync(int releaseId, CancellationToken ct = default);
    Task<List<ReleaseSelectedPackage>> GetByReleaseIdsAsync(List<int> releaseIds, CancellationToken ct = default);
}

public class ReleaseSelectedPackageDataProvider : IReleaseSelectedPackageDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IBuiltInPackageVersionLock _versionLock;

    public ReleaseSelectedPackageDataProvider(IRepository repository, IUnitOfWork unitOfWork, IBuiltInPackageVersionLock versionLock)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _versionLock = versionLock;
    }

    public async Task InsertAllAsync(IEnumerable<ReleaseSelectedPackage> packages, CancellationToken ct = default)
    {
        var selections = packages.ToList();

        // Inside a transaction of the caller (publishing) the versions stay held until that one ends.
        await using var transaction = _repository.Database.CurrentTransaction == null ? await _repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;

        await _versionLock.HoldAsync(selections, ct).ConfigureAwait(false);
        await _repository.InsertAllAsync(selections, ct).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        if (transaction != null) await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<ReleaseSelectedPackage>> GetByReleaseIdAsync(int releaseId, CancellationToken ct = default)
    {
        return await _repository.ToListAsync<ReleaseSelectedPackage>(p => p.ReleaseId == releaseId, ct).ConfigureAwait(false);
    }

    public async Task<List<ReleaseSelectedPackage>> GetByReleaseIdsAsync(List<int> releaseIds, CancellationToken ct = default)
    {
        return await _repository.Query<ReleaseSelectedPackage>(p => releaseIds.Contains(p.ReleaseId)).ToListAsync(ct).ConfigureAwait(false);
    }
}
