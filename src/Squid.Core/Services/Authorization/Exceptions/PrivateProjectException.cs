namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>The caller's role would cover the project if it were not private, so it is answered as a project that does not exist.</summary>
public sealed class PrivateProjectException : ResourceNotFoundException;
