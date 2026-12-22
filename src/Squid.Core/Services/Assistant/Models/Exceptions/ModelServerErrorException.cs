namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>The provider failed or is overloaded (HTTP 5xx, or an error event inside the stream).</summary>
public sealed class ModelServerErrorException(int? statusCode) : ModelCallException(statusCode == null ? "The model provider reported an error while answering" : $"The model provider failed (HTTP {statusCode})", statusCode);
