using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.PackageStorage;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Certificates;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Packages.Storage;

namespace Squid.Core.Services.Security.Rewrap;

/// <summary>
/// Shared compare-and-set rewrap helper for protector-backed entity columns (accounts, certificates, feeds, package stores).
/// Each row is decrypted and re-encrypted under its domain <see cref="EncryptionContext"/> and written only if the stored
/// value is unchanged (compare-and-set), so concurrent user edits are never overwritten.
/// </summary>
internal static class ProtectorColumnRewrapHelper
{
    public static async Task<AtRestRewrapTargetResult> RewrapColumnAsync<TEntity>(
        string targetName,
        IRepository repository,
        IVariableEncryptionService encryptionService,
        EncryptionContext context,
        Expression<Func<TEntity, string>> columnSelector,
        Func<int, string, string, CancellationToken, Task<int>> compareAndSetAsync,
        int maxBatches,
        TimeSpan batchDelay,
        CancellationToken cancellationToken)
        where TEntity : class, IEntity<int>
    {
        cancellationToken.ThrowIfCancellationRequested();

        var getter = columnSelector.Compile();
        var rows = await repository.QueryNoTracking<TEntity>()
            .OrderBy(e => e.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var stale = rows
            .Select(entity => (entity.Id, Value: getter(entity)))
            .Where(row => !string.IsNullOrEmpty(row.Value) && !encryptionService.IsCurrentFormatAndKey(row.Value))
            .ToList();

        if (stale.Count == 0)
            return new AtRestRewrapTargetResult(targetName, RewrappedCount: 0, RemainingCount: 0);

        var toProcess = stale.Take(maxBatches).ToList();
        var rewrapped = 0;

        for (var i = 0; i < toProcess.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (id, oldValue) = toProcess[i];
            var plain = encryptionService.Decrypt(oldValue, context);
            var nextValue = encryptionService.Encrypt(plain, context);

            if (!string.Equals(oldValue, nextValue, StringComparison.Ordinal))
                rewrapped += await compareAndSetAsync(id, oldValue, nextValue, cancellationToken).ConfigureAwait(false);

            if (batchDelay > TimeSpan.Zero && i + 1 < toProcess.Count)
                await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
        }

        var remaining = Math.Max(0, stale.Count - toProcess.Count);
        return new AtRestRewrapTargetResult(targetName, rewrapped, remaining);
    }
}

public sealed class AccountAtRestRewrapTarget(
    IRepository repository,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    public string Name => "deployment_account.credentials";

    public Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
        => ProtectorColumnRewrapHelper.RewrapColumnAsync<DeploymentAccount>(
            Name,
            repository,
            encryptionService,
            DeploymentAccountDataProvider.CredentialsContext,
            a => a.Credentials,
            (id, oldVal, newVal, ct) => repository.ExecuteUpdateAsync<DeploymentAccount>(
                a => a.Id == id && a.Credentials == oldVal,
                s => s.SetProperty(a => a.Credentials, newVal),
                ct),
            maxBatches,
            batchDelay,
            cancellationToken);
}

public sealed class CertificatePasswordAtRestRewrapTarget(
    IRepository repository,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    public string Name => "certificate.password";

    public Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
        => ProtectorColumnRewrapHelper.RewrapColumnAsync<Certificate>(
            Name,
            repository,
            encryptionService,
            CertificateDataProvider.SecretContext,
            c => c.Password,
            (id, oldVal, newVal, ct) => repository.ExecuteUpdateAsync<Certificate>(
                c => c.Id == id && c.Password == oldVal,
                s => s.SetProperty(c => c.Password, newVal),
                ct),
            maxBatches,
            batchDelay,
            cancellationToken);
}

public sealed class CertificateDataAtRestRewrapTarget(
    IRepository repository,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    public string Name => "certificate.certificate_data";

    public Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
        => ProtectorColumnRewrapHelper.RewrapColumnAsync<Certificate>(
            Name,
            repository,
            encryptionService,
            CertificateDataProvider.SecretContext,
            c => c.CertificateData,
            (id, oldVal, newVal, ct) => repository.ExecuteUpdateAsync<Certificate>(
                c => c.Id == id && c.CertificateData == oldVal,
                s => s.SetProperty(c => c.CertificateData, newVal),
                ct),
            maxBatches,
            batchDelay,
            cancellationToken);
}

public sealed class ExternalFeedAtRestRewrapTarget(
    IRepository repository,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    public string Name => "external_feed.password";

    public Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
        => ProtectorColumnRewrapHelper.RewrapColumnAsync<ExternalFeed>(
            Name,
            repository,
            encryptionService,
            ExternalFeedDataProvider.PasswordContext,
            f => f.Password,
            (id, oldVal, newVal, ct) => repository.ExecuteUpdateAsync<ExternalFeed>(
                f => f.Id == id && f.Password == oldVal,
                s => s.SetProperty(f => f.Password, newVal),
                ct),
            maxBatches,
            batchDelay,
            cancellationToken);
}

public sealed class PackageStoreAtRestRewrapTarget(
    IRepository repository,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    public string Name => "package_store.secret";

    public Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
        => ProtectorColumnRewrapHelper.RewrapColumnAsync<PackageStore>(
            Name,
            repository,
            encryptionService,
            PackageStoreDataProvider.SecretContext,
            p => p.Secret,
            (id, oldVal, newVal, ct) => repository.ExecuteUpdateAsync<PackageStore>(
                p => p.Id == id && p.Secret == oldVal,
                s => s.SetProperty(p => p.Secret, newVal),
                ct),
            maxBatches,
            batchDelay,
            cancellationToken);
}
