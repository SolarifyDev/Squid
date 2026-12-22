using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>Resolves the resources a message declares with <c>[ResourceScope]</c> into the targets a permission check must cover.</summary>
public interface IMessageScopeTargetResolver : IScopedDependency
{
    Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(object message, CancellationToken ct);

    /// <summary>The same as if nothing of these projects existed; reads nothing again.</summary>
    Task<IReadOnlyList<ResourceScopeTarget>> ResolveWithoutAsync(object message, IReadOnlySet<int> projectIds, CancellationToken ct);

    /// <summary>
    /// The distinct spaces the message's resources belong to (resources of no space and ids that match nothing add none), and whether any
    /// found resource is a system resource. Answered from the process-wide space cache when every id is known, otherwise by the same resolver
    /// query <see cref="ResolveAsync"/> would run, whose result is then reused for this message.
    /// </summary>
    Task<ResourceSpaces> ResolveSpacesAsync(object message, CancellationToken ct);

    /// <summary>Whether the message names a project, or something inside one, that does not exist.</summary>
    Task<bool> NamesMissingAsync(object message, CancellationToken ct);
}
