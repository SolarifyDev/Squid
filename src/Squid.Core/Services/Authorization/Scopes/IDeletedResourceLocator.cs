using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Also implemented by the resolver of a kind whose records outlive it: a deleted project leaves its process, variables, channels, releases
/// and deployments behind. Only the authorization of a message asks where such a resource was, so naming a deleted one reaches no more than
/// it did while it existed; to everything else it is not found.
/// </summary>
public interface IDeletedResourceLocator
{
    /// <summary>
    /// Where each of <paramref name="ids"/>, none of which exists any more, was: once per space it left something in. One that left nothing
    /// is left out, like one that never existed.
    /// </summary>
    Task<IReadOnlyList<LocatedResource>> LocateDeletedAsync(IReadOnlyCollection<int> ids, CancellationToken ct);
}
