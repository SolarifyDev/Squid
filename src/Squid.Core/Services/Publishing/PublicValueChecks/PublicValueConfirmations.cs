using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Squid.Core.Persistence.Db;

namespace Squid.Core.Services.Publishing.PublicValueChecks;

/// <summary>The <c>public_value_confirmation</c> table.</summary>
public interface IPublicValueConfirmations : IScopedDependency
{
    /// <summary>Those of the hashes a person has confirmed. Throws when it cannot be read: not knowing is no confirmation.</summary>
    Task<List<string>> FindAsync(int feedId, IReadOnlyCollection<string> hashes, CancellationToken ct);

    /// <summary>Adds them in the caller's open transaction.</summary>
    Task AddAsync(IReadOnlyList<PublicValueConfirmation> confirmations, CancellationToken ct);
}

public sealed class PublicValueConfirmations(IRepository repository) : IPublicValueConfirmations
{
    private const string InsertSql = "INSERT INTO public_value_confirmation (feed_id, package_id, name, value_hash, confirmed_by) VALUES ($1, $2, $3, $4, $5) ON CONFLICT (feed_id, value_hash) DO NOTHING";

    /// <summary>Removes those of packages that have no version left. After a version was deleted, in the same transaction.</summary>
    internal const string ForgetGonePackagesSql = "DELETE FROM public_value_confirmation c WHERE NOT EXISTS (SELECT 1 FROM builtin_package b WHERE b.feed_id = c.feed_id AND lower(b.package_id) = lower(c.package_id))";

    public Task<List<string>> FindAsync(int feedId, IReadOnlyCollection<string> hashes, CancellationToken ct)
    {
        return repository.Database.SqlQueryRaw<string>("SELECT value_hash AS \"Value\" FROM public_value_confirmation WHERE feed_id = {0} AND value_hash = ANY({1})", feedId, hashes.ToArray()).ToListAsync(ct);
    }

    public Task AddAsync(IReadOnlyList<PublicValueConfirmation> confirmations, CancellationToken ct)
    {
        if (repository.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction transaction)
            throw new InvalidOperationException("A confirmation is stored together with what it is for: it needs an open transaction");

        return InsertAsync(transaction, confirmations, ct);
    }

    /// <summary>The one statement that writes a confirmation. It takes the transaction of what the confirmation is for, so that neither is ever there without the other.</summary>
    internal static async Task InsertAsync(NpgsqlTransaction transaction, IEnumerable<PublicValueConfirmation> confirmations, CancellationToken ct)
    {
        foreach (var confirmation in confirmations.Where(c => c.ValueHash != null))
        {
            await using var command = new NpgsqlCommand(InsertSql, transaction.Connection, transaction);

            foreach (var value in new object[] { confirmation.FeedId, confirmation.PackageId, confirmation.Name, confirmation.ValueHash, confirmation.ConfirmedBy }) command.Parameters.Add(new NpgsqlParameter { Value = value });

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}
