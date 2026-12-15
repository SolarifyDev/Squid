namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>The endpoint path or the model is unknown to the provider (HTTP 404).</summary>
public sealed class ModelNotFoundException() : ModelCallException("The model provider does not know this endpoint path or model name (HTTP 404)", 404);
