using System.Linq.Expressions;
using Npgsql;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.PackageStorage;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Certificates;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Setup.Secrets;
using Squid.Message.Enums;

namespace Squid.Core.Services.Security.Rewrap;

internal sealed class RewrapColumnRow
{
    public int Id { get; init; }

    public string Value { get; init; }
}

/// <summary>
/// Shared compare-and-set rewrap helper for protector-backed entity columns (accounts, certificates, feeds, package stores).
/// Projects only <c>(Id, Value)</c> with SQL prefix exclusion and keyset paging (so large tables and blobs are never loaded
/// all at once), caps and throttles both successes and unreadable rows, and writes via compare-and-set so concurrent user
/// edits are never overwritten.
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

        var staleQuery = BuildStaleQuery(repository, encryptionService, rowProjection);
        var pageSize = Math.Max(1, maxBatches);
        var lastId = int.MinValue;
        var rewrapped = 0;
        var failed = 0;
        var attempted = 0;

        while (attempted < maxBatches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var cursor = lastId;
            var page = await staleQuery
                .Where(r => r.Id > cursor)
                .OrderBy(r => r.Id)
                .Take(pageSize)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            if (page.Count == 0)
                break;

            foreach (var row in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastId = row.Id;

                if (attempted >= maxBatches)
                    break;

                if (string.IsNullOrEmpty(row.Value) || encryptionService.IsCurrentFormatAndKey(row.Value))
                    continue;

                var didWork = false;
                try
                {
                    var plain = encryptionService.Decrypt(row.Value, context);
                    var nextValue = encryptionService.Encrypt(plain, context);

                    if (!string.Equals(row.Value, nextValue, StringComparison.Ordinal))
                    {
                        rewrapped += await compareAndSetAsync(row.Id, row.Value, nextValue, cancellationToken).ConfigureAwait(false);
                        attempted++;
                        didWork = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    attempted++;
                    didWork = true;
                    Log.Warning(ex, "At-rest rewrap skipped unreadable row in {TargetName} (Id={EntityId})", targetName, row.Id);
                }

                if (didWork && batchDelay > TimeSpan.Zero && attempted < maxBatches)
                    await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
            }

            if (page.Count < pageSize)
                break;
        }

        var remaining = await staleQuery.CountAsync(cancellationToken).ConfigureAwait(false);
        return new AtRestRewrapTargetResult(targetName, rewrapped, remaining, failed);
    }

    private static IQueryable<RewrapColumnRow> BuildStaleQuery<TEntity>(
        IRepository repository,
        IVariableEncryptionService encryptionService,
        Expression<Func<TEntity, RewrapColumnRow>> rowProjection)
        where TEntity : class, IEntity<int>
    {
        var projected = repository.QueryNoTracking<TEntity>()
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

        return projected;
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

        var staleQuery = BuildStaleQuery();
        var pageSize = Math.Max(1, maxBatches);
        int? lastActionId = null;
        string lastPropertyName = null;
        var rewrapped = 0;
        var failed = 0;
        var attempted = 0;

        while (attempted < maxBatches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pageQuery = staleQuery;
            if (lastActionId.HasValue)
            {
                var cursorActionId = lastActionId.Value;
                var cursorPropertyName = lastPropertyName;
                pageQuery = pageQuery.Where(p => p.ActionId > cursorActionId
                    || (p.ActionId == cursorActionId && string.Compare(p.PropertyName, cursorPropertyName) > 0));
            }

            var page = await pageQuery
                .OrderBy(p => p.ActionId)
                .ThenBy(p => p.PropertyName)
                .Take(pageSize)
                .Select(p => new { p.ActionId, p.PropertyName, p.PropertyValue })
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            if (page.Count == 0)
                break;

            foreach (var row in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastActionId = row.ActionId;
                lastPropertyName = row.PropertyName;

                if (attempted >= maxBatches)
                    break;

                if (!SecretActionProperties.IsSecret(row.PropertyName)
                    || !SecretActionProperties.LooksEncrypted(row.PropertyValue)
                    || encryptionService.IsCurrentFormatAndKey(row.PropertyValue))
                    continue;

                var didWork = false;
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
                        attempted++;
                        didWork = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    attempted++;
                    didWork = true;
                    Log.Warning(ex,
                        "At-rest rewrap skipped unreadable action property (ActionId={ActionId}, PropertyName={PropertyName})",
                        row.ActionId, row.PropertyName);
                }

                if (didWork && batchDelay > TimeSpan.Zero && attempted < maxBatches)
                    await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
            }

            if (page.Count < pageSize)
                break;
        }

        var remaining = await staleQuery.CountAsync(cancellationToken).ConfigureAwait(false);
        return new AtRestRewrapTargetResult(Name, rewrapped, remaining, failed);
    }

    private IQueryable<DeploymentActionProperty> BuildStaleQuery()
    {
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

        return query;
    }
}

public sealed class MachineEndpointAtRestRewrapTarget(
    IRepository repository,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    /// <summary>
    /// Communication styles whose endpoint DTO defines at least one <c>[SecretField]</c> property, discovered
    /// dynamically from <see cref="MachineChanges.EndpointType"/> and <see cref="EndpointSecretFields.HasSecretField"/>.
    /// Pushed into PostgreSQL via <see cref="PostgresFunctions.JsonValue"/> so non-secret targets (Tentacle, K8sAgent)
    /// are never hydrated or parsed on every recurring tick.
    /// </summary>
    internal static readonly string[] SecretCommunicationStyles = DiscoverSecretCommunicationStyles();

    public string Name => "machine.endpoint";

    public async Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (SecretCommunicationStyles.Length == 0)
            return new AtRestRewrapTargetResult(Name, RewrappedCount: 0, RemainingCount: 0, FailedCount: 0);

        var secretEndpoints = BuildSecretEndpointsQuery();
        var pageSize = Math.Max(1, maxBatches);
        var lastId = int.MinValue;
        var rewrapped = 0;
        var failed = 0;
        var attempted = 0;
        var reachedEnd = false;

        while (attempted < maxBatches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var cursor = lastId;
            var page = await secretEndpoints
                .Where(m => m.Id > cursor)
                .OrderBy(m => m.Id)
                .Take(pageSize)
                .Select(m => new RewrapColumnRow { Id = m.Id, Value = m.Endpoint })
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            if (page.Count == 0)
            {
                reachedEnd = true;
                break;
            }

            foreach (var row in page)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (attempted >= maxBatches)
                    break;

                lastId = row.Id;

                var endpointType = MachineChanges.EndpointType(CommunicationStyleParser.Parse(row.Value));
                if (endpointType == null)
                    continue;

                var didWork = false;
                try
                {
                    if (!EndpointSecretFields.TryRewrap(row.Value, endpointType, encryptionService, out var updatedJson))
                        continue;

                    rewrapped += await repository.ExecuteUpdateAsync<Machine>(
                        m => m.Id == row.Id && m.Endpoint == row.Value,
                        s => s.SetProperty(m => m.Endpoint, updatedJson),
                        cancellationToken).ConfigureAwait(false);
                    attempted++;
                    didWork = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    attempted++;
                    didWork = true;
                    Log.Warning(ex, "At-rest rewrap skipped unreadable machine endpoint (MachineId={MachineId})", row.Id);
                }

                if (didWork && batchDelay > TimeSpan.Zero && attempted < maxBatches)
                    await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
            }

            if (page.Count < pageSize)
            {
                reachedEnd = true;
                break;
            }
        }

        // Stop scanning once maxBatches is hit instead of parsing every remaining machine row; when we stopped early,
        // report an upper bound via a single SQL count over remaining secret-bearing machine rows past lastId.
        var remaining = failed;
        if (!reachedEnd)
        {
            var remainingCursor = lastId;
            remaining += await secretEndpoints.CountAsync(m => m.Id > remainingCursor, cancellationToken).ConfigureAwait(false);
        }

        return new AtRestRewrapTargetResult(Name, rewrapped, remaining, failed);
    }

    private IQueryable<Machine> BuildSecretEndpointsQuery()
    {
        var styles = SecretCommunicationStyles;
        return repository.QueryNoTracking<Machine>(m => m.Endpoint != null
            && (styles.Contains(PostgresFunctions.JsonValue(m.Endpoint, "CommunicationStyle"))
                || styles.Contains(PostgresFunctions.JsonValue(m.Endpoint, "communicationStyle"))));
    }

    private static string[] DiscoverSecretCommunicationStyles() =>
        Enum.GetValues<CommunicationStyle>()
            .Where(style => EndpointSecretFields.HasSecretField(MachineChanges.EndpointType(style)))
            .Select(style => style.ToString())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
}

public sealed class ServerSecretAtRestRewrapTarget(
    SquidDbContext db,
    IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    private const string SelectAllSql = "SELECT name, value FROM server_secret ORDER BY name";
    private const string SwapSql = "UPDATE server_secret SET value = $2 WHERE name = $1 AND value = $3";

    public string Name => "server_secret.value";

    public async Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var connStr = db?.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connStr))
            return new AtRestRewrapTargetResult(Name, RewrappedCount: 0, RemainingCount: 0, FailedCount: 0);

        var rows = new List<(string SecretName, string Value)>();

        await using var connection = new NpgsqlConnection(connStr);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (var selectCmd = new NpgsqlCommand(SelectAllSql, connection))
        await using (var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var name = reader.GetString(0);
                var value = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (!string.IsNullOrEmpty(value) && !encryptionService.IsCurrentFormatAndKey(value))
                    rows.Add((name, value));
            }
        }

        if (rows.Count == 0)
            return new AtRestRewrapTargetResult(Name, RewrappedCount: 0, RemainingCount: 0, FailedCount: 0);

        var rewrapped = 0;
        var failed = 0;
        var attempted = 0;

        for (var i = 0; i < rows.Count && attempted < maxBatches; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (secretName, oldValue) = rows[i];
            var didWork = false;
            try
            {
                var plain = encryptionService.Decrypt(oldValue, ServerSecretStore.Context);
                var nextValue = encryptionService.Encrypt(plain, ServerSecretStore.Context);

                if (!string.Equals(oldValue, nextValue, StringComparison.Ordinal))
                {
                    await using var swapCmd = new NpgsqlCommand(SwapSql, connection);
                    swapCmd.Parameters.AddWithValue(secretName);
                    swapCmd.Parameters.AddWithValue(nextValue);
                    swapCmd.Parameters.AddWithValue(oldValue);

                    rewrapped += await swapCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    attempted++;
                    didWork = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                attempted++;
                didWork = true;
                Log.Warning(ex, "At-rest rewrap skipped unreadable server_secret row (SecretName={SecretName})", secretName);
            }

            if (didWork && batchDelay > TimeSpan.Zero && attempted < maxBatches && i + 1 < rows.Count)
                await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
        }

        var remaining = Math.Max(0, rows.Count - (attempted - failed));
        return new AtRestRewrapTargetResult(Name, rewrapped, remaining, failed);
    }
}
