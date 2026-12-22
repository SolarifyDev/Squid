namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>What the message names is in a private project hidden from the caller, or does not exist. The answer does not say which.</summary>
public sealed class PrivateProjectException : ResourceNotFoundException;
