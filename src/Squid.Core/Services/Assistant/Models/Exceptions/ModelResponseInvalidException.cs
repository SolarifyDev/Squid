namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>The provider answered, but not in the wire format expected (another HTTP status, a stream that is not events, a malformed event).</summary>
public sealed class ModelResponseInvalidException(string reason, int? statusCode = null) : ModelCallException($"The model endpoint answered in an unexpected way: {reason}", statusCode);
