namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>What the message names is in a private project the caller's role would cover otherwise, or does not exist. The answer does not say which.</summary>
public sealed class PrivateProjectException : ResourceNotFoundException;
