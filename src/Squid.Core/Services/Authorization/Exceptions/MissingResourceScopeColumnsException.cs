namespace Squid.Core.Services.Authorization.Exceptions;

public class MissingResourceScopeColumnsException(Type entityType) : InvalidOperationException($"{entityType.Name} has no resource scope columns, so a list of it cannot be narrowed to a role's scope")
{
    public Type EntityType { get; } = entityType;
}
