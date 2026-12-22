using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Squid.IntegrationTests.Helpers;

/// <summary>Counts the queries a container sends to Postgres, by the integer values they were asked with, from any number of scopes at once.</summary>
public sealed class SqlCounter : DbCommandInterceptor
{
    private readonly ConcurrentDictionary<int, int> _selects = new();

    /// <summary>How many queries took <paramref name="id"/> as a parameter: with an id no other table row in the test has, those of one row's readers.</summary>
    public int SelectsOf(int id) => _selects.GetValueOrDefault(id);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal))
            foreach (var id in command.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<int>().Distinct()) _selects.AddOrUpdate(id, 1, (_, count) => count + 1);

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
}
