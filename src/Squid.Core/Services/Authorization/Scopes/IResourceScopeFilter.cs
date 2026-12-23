using Squid.Core.Persistence.Entities;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Narrows a list to what the caller of the message being handled may see under their role scopes. Callers without a restricted scope
/// (system administrators, roles with no project/environment/project group restriction, internal callers, code running outside a message)
/// get the query back unchanged. Only list and summary reads call this; a command's own lookups must see every row.
/// </summary>
public interface IResourceScopeFilter : IScopedDependency
{
    Task<IQueryable<T>> RestrictAsync<T>(IQueryable<T> query, CancellationToken ct);

    Task<List<T>> FilterAsync<T>(IEnumerable<T> items, CancellationToken ct) where T : class, IEntity<int>;

    /// <summary>Whether the caller's scope can hide any <typeparamref name="T"/> at all; false means a list of it is returned whole.</summary>
    Task<bool> RestrictsAsync<T>(CancellationToken ct);
}
