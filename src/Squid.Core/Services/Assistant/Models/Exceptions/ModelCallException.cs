namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>
/// A call to a model failed. Messages carry the HTTP status and a short reason only: never the provider's response body, the API key or the request,
/// because both travel to logs and to the admin who pressed Test.
/// </summary>
public abstract class ModelCallException(string message, int? statusCode = null) : InvalidOperationException(message)
{
    public int? StatusCode { get; } = statusCode;
}
