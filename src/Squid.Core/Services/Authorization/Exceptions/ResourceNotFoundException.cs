namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>
/// A refusal that answers as if the resources did not exist, so a caller cannot learn what lives in a space they hold no permission in. Every
/// reason carries the same message; the subclass says which reason it was, for logs and tests only.
/// </summary>
public abstract class ResourceNotFoundException() : InvalidOperationException(PublicMessage)
{
    public const string PublicMessage = "The requested resource was not found";
}
