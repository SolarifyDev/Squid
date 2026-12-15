namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>The provider is limiting requests (HTTP 429).</summary>
public sealed class ModelRateLimitedException() : ModelCallException("The model provider is rate limiting requests (HTTP 429)", 429);
