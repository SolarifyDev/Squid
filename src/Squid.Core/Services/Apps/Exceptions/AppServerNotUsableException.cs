namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>The chosen server cannot run an app now; the message says why in plain words.</summary>
public sealed class AppServerNotUsableException(string serverName, string reason) : InvalidOperationException($"{serverName} cannot run this app: {reason}")
{
    public string ServerName { get; } = serverName;

    public string Reason { get; } = reason;
}
