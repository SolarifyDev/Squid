namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>The stream ended before the answer finished (no final event): the peer closed it early. Unlike a malformed answer it is worth asking again.</summary>
public sealed class ModelStreamEndedEarlyException() : ModelCallException("The model endpoint ended the stream before the answer finished");
