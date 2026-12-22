namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>The provider refused the key (HTTP 401 or 403).</summary>
public sealed class ModelUnauthorizedException(int statusCode) : ModelCallException($"The model provider refused the API key (HTTP {statusCode})", statusCode);
