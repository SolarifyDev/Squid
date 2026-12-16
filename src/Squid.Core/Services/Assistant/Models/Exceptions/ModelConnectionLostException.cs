namespace Squid.Core.Services.Assistant.Models.Exceptions;

/// <summary>The connection to the model broke while the answer was coming (the peer vanished, reset it, or stopped answering the keep-alive probes). An unreachable model of its own kind, so it ends a run with its own words.</summary>
public sealed class ModelConnectionLostException(string reason) : ModelCallException($"The connection to the model was lost: {reason}");
