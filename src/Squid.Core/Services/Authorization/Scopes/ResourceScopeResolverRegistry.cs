using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes;

public sealed class ResourceScopeResolverRegistry(IEnumerable<IResourceScopeResolver> resolvers) : IResourceScopeResolverRegistry
{
    private readonly Dictionary<ResourceKind, IResourceScopeResolver> _byKind = resolvers.ToDictionary(r => r.Kind);

    public IResourceScopeResolver Get(ResourceKind kind) => _byKind.TryGetValue(kind, out var resolver) ? resolver : throw new MissingResourceScopeResolverException(kind);
}
