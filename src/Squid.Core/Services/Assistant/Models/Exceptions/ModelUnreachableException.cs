namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>No answer came: the host could not be reached, the connection broke, or the request timed out.</summary>
public sealed class ModelUnreachableException(string reason) : ModelCallException($"The model endpoint could not be reached: {reason}");
