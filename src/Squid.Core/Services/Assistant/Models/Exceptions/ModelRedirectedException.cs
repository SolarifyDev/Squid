namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>The endpoint answered with a redirect (any 3xx). The assistant never follows one: it would carry the API key and the conversation to another host. The address it redirects to is deliberately not kept.</summary>
public sealed class ModelRedirectedException(int statusCode) : ModelCallException($"The model endpoint redirected the request to another address (HTTP {statusCode}); the assistant does not follow redirects", statusCode);
