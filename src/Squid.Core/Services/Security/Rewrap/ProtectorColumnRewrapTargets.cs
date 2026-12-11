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

internal sealed class RewrapColumnRow
{
    public int Id { get; init; }

    public string Value { get; init; }
}

/// <summary>
/// Shared compare-and-set rewrap helper for protector-backed entity columns (accounts, certificates, feeds, package stores).
/// Projects only <c>(Id, Value)</c> with SQL prefix exclusion (so already-current rows and large blobs are never hydrated),
/// isolates unreadable rows so one corrupt row never starves subsequent rows, and writes via compare-and-set so concurrent
/// user edits are never overwritten.
/// </summary>
internal static class ProtectorColumnRewrapHelper
{
    public static async Task<AtRestRewrapTargetResult> RewrapColumnAsync<TEntity>(
        string targetName,
        IRepository repository,
        IVariableEncryptionService encryptionService,
        EncryptionContext context,
        Expression<Func<TEntity, RewrapColumnRow>> rowProjection,
        Func<int, string, string, CancellationToken, Task<int>> compareAndSetAsync,
        int maxBatches,
        TimeSpan batchDelay,
        CancellationToken cancellationToken)
        where TEntity : class, IEntity<int>
    {
        cancellationToken.ThrowIfCancellationRequested();

        var projected = repository.QueryNoTracking<TEntity>()
            .OrderBy(e => e.Id)
            .Select(rowProjection)
            .Where(r => r.Value != null && r.Value != "");

        var currentPrefixes = encryptionService.GetCurrentEnvelopeSqlPrefixes();
        if (currentPrefixes is { Count: > 0 })
        {
            foreach (var prefix in currentPrefixes)
            {
                var p = prefix;
                projected = projected.Where(r => !r.Value.StartsWith(p));
            }
        }

        var rows = await projected.ToListAsync(cancellationToken).ConfigureAwait(false);
        var stale = rows
            .Where(row => !string.IsNullOrEmpty(row.Value) && !encryptionService.IsCurrentFormatAndKey(row.Value))
            .ToList();

        if (stale.Count == 0)
            return new AtRestRewrapTargetResult(targetName, RewrappedCount: 0, RemainingCount: 0, FailedCount: 0);

        var rewrapped = 0;
        var failed = 0;
        var succeeded = 0;

        for (var i = 0; i < stale.Count && succeeded < maxBatches; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var id = stale[i].Id;
            var oldValue = stale[i].Value;
            try
            {
                var plain = encryptionService.Decrypt(oldValue, context);
                var nextValue = encryptionService.Encrypt(plain, context);

                if (!string.Equals(oldValue, nextValue, StringComparison.Ordinal))
                {
                    rewrapped += await compareAndSetAsync(id, oldValue, nextValue, cancellationToken).ConfigureAwait(false);
                    succeeded++;

                    if (batchDelay > TimeSpan.Zero && succeeded < maxBatches && i + 1 < stale.Count)
                        await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warning(ex, "At-rest rewrap skipped unreadable row in {TargetName} (Id={EntityId})", targetName, id);
            }
        }

        var remaining = Math.Max(0, stale.Count - succeeded);
        return new AtRestRewrapTargetResult(targetName, rewrapped, remaining, failed);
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
            a => new RewrapColumnRow { Id = a.Id, Value = a.Credentials },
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
            CertificateDataProvider.PasswordContext,
            c => new RewrapColumnRow { Id = c.Id, Value = c.Password },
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
            CertificateDataProvider.CertificateDataContext,
            c => new RewrapColumnRow { Id = c.Id, Value = c.CertificateData },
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
            f => new RewrapColumnRow { Id = f.Id, Value = f.Password },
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
            p => new RewrapColumnRow { Id = p.Id, Value = p.Secret },
            (id, oldVal, newVal, ct) => repository.ExecuteUpdateAsync<PackageStore>(
                p => p.Id == id && p.Secret == oldVal,
                s => s.SetProperty(p => p.Secret, newVal),
                ct),
            maxBatches,
            batchDelay,
            cancellationToken);
}

public sealed class DeploymentActionPropertyAtRestRewrapTarget(
    IRepository repository,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    public string Name => "deployment_action_property.property_value";

    public async Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Only consider already-encrypted rows (never alter plaintext #{Variable} references or non-secret properties).
        var query = repository.QueryNoTracking<DeploymentActionProperty>(
            p => p.PropertyValue != null && p.PropertyValue.StartsWith("SQUID_ENCRYPTED"));

        var currentPrefixes = encryptionService.GetCurrentEnvelopeSqlPrefixes();
        if (currentPrefixes is { Count: > 0 })
        {
            foreach (var prefix in currentPrefixes)
            {
                var p = prefix;
                query = query.Where(row => !row.PropertyValue.StartsWith(p));
            }
        }

        var rows = await query
            .OrderBy(p => p.ActionId)
            .ThenBy(p => p.PropertyName)
            .Select(p => new { p.ActionId, p.PropertyName, p.PropertyValue })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var stale = rows
            .Where(r => SecretActionProperties.IsSecret(r.PropertyName)
                && SecretActionProperties.LooksEncrypted(r.PropertyValue)
                && !encryptionService.IsCurrentFormatAndKey(r.PropertyValue))
            .ToList();

        if (stale.Count == 0)
            return new AtRestRewrapTargetResult(Name, RewrappedCount: 0, RemainingCount: 0, FailedCount: 0);

        var rewrapped = 0;
        var failed = 0;
        var succeeded = 0;

        for (var i = 0; i < stale.Count && succeeded < maxBatches; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var row = stale[i];
            try
            {
                var plain = encryptionService.Decrypt(row.PropertyValue, SecretActionProperties.Context);
                var nextValue = encryptionService.Encrypt(plain, SecretActionProperties.Context);

                if (!string.Equals(row.PropertyValue, nextValue, StringComparison.Ordinal))
                {
                    rewrapped += await repository.ExecuteUpdateAsync<DeploymentActionProperty>(
                        p => p.ActionId == row.ActionId && p.PropertyName == row.PropertyName && p.PropertyValue == row.PropertyValue,
                        s => s.SetProperty(p => p.PropertyValue, nextValue),
                        cancellationToken).ConfigureAwait(false);
                    succeeded++;

                    if (batchDelay > TimeSpan.Zero && succeeded < maxBatches && i + 1 < stale.Count)
                        await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warning(ex,
                    "At-rest rewrap skipped unreadable action property (ActionId={ActionId}, PropertyName={PropertyName})",
                    row.ActionId, row.PropertyName);
            }
        }

        var remaining = Math.Max(0, stale.Count - succeeded);
        return new AtRestRewrapTargetResult(Name, rewrapped, remaining, failed);
    }
}
