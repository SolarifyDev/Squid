namespace Squid.Core.Services.ProjectTriggers.Exceptions;

/// <summary>
/// Raised by trigger handlers when configuration fails validation with a fixed, user-safe message that may be surfaced in API and plan errors.
/// </summary>
public sealed class ProjectTriggerConfigurationException(string message) : ArgumentException(message);
