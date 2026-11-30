using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>Resolves the resources a message declares with <c>[ResourceScope]</c> into the targets a permission check must cover.</summary>
public interface IMessageScopeTargetResolver : IScopedDependency
{
    Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(object message, CancellationToken ct);
}
