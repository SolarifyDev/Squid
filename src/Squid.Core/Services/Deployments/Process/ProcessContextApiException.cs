namespace Squid.Core.Services.Deployments.Process;

public sealed class ProcessContextMismatchException(string message) : InvalidOperationException(message);
