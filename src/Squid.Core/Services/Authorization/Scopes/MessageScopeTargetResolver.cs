using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

public sealed class MessageScopeTargetResolver(IResourceScopeResolverRegistry registry) : IMessageScopeTargetResolver
{
    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(object message, CancellationToken ct)
    {
        var declarations = MessageScopeDeclarations.For(message.GetType());

        if (declarations.Count == 0) return [];

        var perProperty = await ResolveEachAsync(declarations, message, ct).ConfigureAwait(false);

        return ResourceScopeTargets.Combine(perProperty);
    }

    private async Task<IReadOnlyList<IReadOnlyList<ResourceScopeTarget>>> ResolveEachAsync(IReadOnlyList<ResourceScopeDeclaration> declarations, object message, CancellationToken ct)
    {
        var perProperty = new List<IReadOnlyList<ResourceScopeTarget>>();

        foreach (var declaration in declarations)
            perProperty.Add(await ResolveDeclarationAsync(declaration, message, ct).ConfigureAwait(false));

        return perProperty;
    }

    private async Task<IReadOnlyList<ResourceScopeTarget>> ResolveDeclarationAsync(ResourceScopeDeclaration declaration, object message, CancellationToken ct)
    {
        var ids = MessageScopeDeclarations.ReadIds(declaration, message).ToList();

        if (ids.Count == 0) return [];

        return await registry.Get(declaration.Kind).ResolveAsync(ids, ct).ConfigureAwait(false);
    }
}
