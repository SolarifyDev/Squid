namespace Squid.Core.Services.Account.ApiKeys.Exceptions;

/// <summary>An install bootstrap key is replaced through its own rotate endpoint, which also regenerates what install scripts embed. Mapped to 409.</summary>
public sealed class BootstrapApiKeyNotRevocableException(int apiKeyId) : InvalidOperationException($"API key {apiKeyId} is an install bootstrap key: rotate it through the bootstrap-key rotate endpoint instead")
{
    public int ApiKeyId { get; } = apiKeyId;
}
