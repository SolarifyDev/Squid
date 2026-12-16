namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>
/// A call to a model failed. Messages carry the HTTP status and a short reason only: never the provider's response body, the API key or the request,
/// because both travel to logs and to the admin who pressed Test.
/// </summary>
public abstract class ModelCallException(string message, int? statusCode = null) : InvalidOperationException(message)
{
    public int? StatusCode { get; } = statusCode;

    /// <summary>What the provider said about trying again (<c>Retry-After</c>, <c>x-should-retry</c>); null when the failure did not come from a response or it said nothing.</summary>
    public ModelRetryAdvice RetryAdvice { get; set; }
}
