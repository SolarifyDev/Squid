using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes;

public interface IResourceScopeResolverRegistry : IScopedDependency
{
    IResourceScopeResolver Get(ResourceKind kind);
}
