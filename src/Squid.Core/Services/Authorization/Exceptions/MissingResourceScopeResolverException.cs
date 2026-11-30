using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Exceptions;

public class MissingResourceScopeResolverException(ResourceKind kind) : InvalidOperationException($"No resource scope resolver is registered for {kind}")
{
    public ResourceKind Kind { get; } = kind;
}
