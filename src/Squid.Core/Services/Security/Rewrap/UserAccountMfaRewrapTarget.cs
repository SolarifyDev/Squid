using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;

namespace Squid.Core.Services.Security.Rewrap;

/// <summary>
/// Rewraps stale <see cref="UserAccountMfa.SecretCiphertext"/> and <see cref="UserAccountMfa.PendingSecretCiphertext"/>
/// columns under each row's <c>(EncryptionPurposes.TwoFactorSecret, UserAccountId)</c> context using per-column
/// compare-and-set updates and keyset paging on <see cref="UserAccountMfa.UserAccountId"/>.
/// </summary>
public sealed class UserAccountMfaRewrapTarget(
    IRepository repository,
    IVariableEncryptionService encryptionService) : IV3OnlyAtRestRewrapTarget
{
    private static readonly MethodInfo StringStartsWithMethod =
        typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)]);

    public string Name => "user_account_mfa";

    public async Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var currentPrefixes = encryptionService.GetCurrentV3EnvelopeSqlPrefixes();
        if (currentPrefixes is not { Count: > 0 })
            return new AtRestRewrapTargetResult(Name, 0, 0, 0);

        var staleQuery = BuildStaleQuery(currentPrefixes);
        var pageSize = Math.Max(1, maxBatches);
        var maxFailures = Math.Max(maxBatches * 4, 200);
        var lastUserAccountId = int.MinValue;
        var rewrapped = 0;
        var failed = 0;
        var rewrapWork = 0;

        while (rewrapWork < maxBatches && failed < maxFailures)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var cursor = lastUserAccountId;
            var page = await staleQuery
                .Where(m => m.UserAccountId > cursor)
                .OrderBy(m => m.UserAccountId)
                .Take(pageSize)
                .Select(m => new { m.UserAccountId, m.SecretCiphertext, m.PendingSecretCiphertext })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (page.Count == 0)
                break;

            foreach (var row in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastUserAccountId = row.UserAccountId;

                if (rewrapWork >= maxBatches || failed >= maxFailures)
                    break;

                var context = new EncryptionContext(EncryptionPurposes.TwoFactorSecret, row.UserAccountId);

                var secretOutcome = await RewrapColumnAsync(
                    row.UserAccountId,
                    nameof(UserAccountMfa.SecretCiphertext),
                    row.SecretCiphertext,
                    context,
                    (uid, oldVal, newVal, ct) => repository.ExecuteUpdateAsync<UserAccountMfa>(
                        m => m.UserAccountId == uid && m.SecretCiphertext == oldVal,
                        s => s.SetProperty(m => m.SecretCiphertext, newVal),
                        ct),
                    cancellationToken).ConfigureAwait(false);

                if (secretOutcome.DidWork)
                {
                    rewrapped += secretOutcome.Rewrapped;
                    failed += secretOutcome.Failed;
                    if (secretOutcome.Failed == 0)
                        rewrapWork++;

                    if (batchDelay > TimeSpan.Zero && secretOutcome.Failed == 0 && rewrapWork < maxBatches)
                        await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
                }

                if (rewrapWork >= maxBatches || failed >= maxFailures)
                    break;

                var pendingOutcome = await RewrapColumnAsync(
                    row.UserAccountId,
                    nameof(UserAccountMfa.PendingSecretCiphertext),
                    row.PendingSecretCiphertext,
                    context,
                    (uid, oldVal, newVal, ct) => repository.ExecuteUpdateAsync<UserAccountMfa>(
                        m => m.UserAccountId == uid && m.PendingSecretCiphertext == oldVal,
                        s => s.SetProperty(m => m.PendingSecretCiphertext, newVal),
                        ct),
                    cancellationToken).ConfigureAwait(false);

                if (pendingOutcome.DidWork)
                {
                    rewrapped += pendingOutcome.Rewrapped;
                    failed += pendingOutcome.Failed;
                    if (pendingOutcome.Failed == 0)
                        rewrapWork++;

                    if (batchDelay > TimeSpan.Zero && pendingOutcome.Failed == 0 && rewrapWork < maxBatches)
                        await Task.Delay(batchDelay, cancellationToken).ConfigureAwait(false);
                }
            }

            if (page.Count < pageSize)
                break;
        }

        var remaining = await staleQuery.CountAsync(cancellationToken).ConfigureAwait(false);
        return new AtRestRewrapTargetResult(Name, rewrapped, remaining, failed);
    }

    private async Task<(int Rewrapped, int Failed, bool DidWork)> RewrapColumnAsync(
        int userAccountId,
        string columnName,
        string currentValue,
        EncryptionContext context,
        Func<int, string, string, CancellationToken, Task<int>> compareAndSetAsync,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(currentValue) || encryptionService.IsCurrentV3Key(currentValue))
            return (0, 0, false);

        if (!VariableEncryptionService.IsModernEnvelope(currentValue))
        {
            Log.Warning(
                "At-rest rewrap refused unencrypted or malformed value in {TargetName}.{ColumnName} (UserAccountId={UserAccountId})",
                Name, columnName, userAccountId);
            return (0, 1, true);
        }

        try
        {
            var plain = encryptionService.Decrypt(currentValue, context);
            var nextValue = encryptionService.EncryptV3(plain, context);

            if (string.Equals(currentValue, nextValue, StringComparison.Ordinal))
                return (0, 0, false);

            var updated = await compareAndSetAsync(userAccountId, currentValue, nextValue, cancellationToken).ConfigureAwait(false);
            return (updated, 0, true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex,
                "At-rest rewrap skipped unreadable row in {TargetName}.{ColumnName} (UserAccountId={UserAccountId})",
                Name, columnName, userAccountId);
            return (0, 1, true);
        }
    }

    private IQueryable<UserAccountMfa> BuildStaleQuery(IReadOnlyList<string> currentPrefixes)
    {
        var parameter = Expression.Parameter(typeof(UserAccountMfa), "m");

        var secretStale = BuildColumnStaleExpression(parameter, nameof(UserAccountMfa.SecretCiphertext), currentPrefixes);
        var pendingStale = BuildColumnStaleExpression(parameter, nameof(UserAccountMfa.PendingSecretCiphertext), currentPrefixes);
        var predicate = Expression.Lambda<Func<UserAccountMfa, bool>>(Expression.OrElse(secretStale, pendingStale), parameter);

        return repository.QueryNoTracking<UserAccountMfa>().Where(predicate);
    }

    private static Expression BuildColumnStaleExpression(
        ParameterExpression parameter,
        string propertyName,
        IReadOnlyList<string> currentPrefixes)
    {
        var property = Expression.Property(parameter, propertyName);
        Expression condition = Expression.AndAlso(
            Expression.NotEqual(property, Expression.Constant(null, typeof(string))),
            Expression.NotEqual(property, Expression.Constant(string.Empty, typeof(string))));

        if (currentPrefixes is { Count: > 0 })
        {
            foreach (var prefix in currentPrefixes)
            {
                var startsWith = Expression.Call(property, StringStartsWithMethod, Expression.Constant(prefix, typeof(string)));
                condition = Expression.AndAlso(condition, Expression.Not(startsWith));
            }
        }

        return condition;
    }
}
