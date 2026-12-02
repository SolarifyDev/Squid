using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>Resolves the resources a message declares with <c>[ResourceScope]</c> into the targets a permission check must cover.</summary>
public interface IMessageScopeTargetResolver : IScopedDependency
{
    Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(object message, CancellationToken ct);

    /// <summary>
    /// The distinct spaces the message's resources belong to (resources of no space and ids that match nothing add none). Answered from the
    /// process-wide space cache when every id is known, otherwise by the same resolver query <see cref="ResolveAsync"/> would run, whose
    /// result is then reused for this message.
    /// </summary>
    Task<IReadOnlyCollection<int>> ResolveSpacesAsync(object message, CancellationToken ct);
}
