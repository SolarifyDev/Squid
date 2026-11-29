namespace Squid.Core.Services.Authorization.Exceptions;

public class InvalidResourceScopeDeclarationException(Type messageType, string path, Type propertyType) : InvalidOperationException($"[ResourceScope] on {messageType.Name}.{path} must be an int, int? or a collection of them, not {propertyType.Name}")
{
    public Type MessageType { get; } = messageType;

    public string Path { get; } = path;
}
