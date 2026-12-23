namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>A new version named another server than the one the app runs on: it would leave the old one running there.</summary>
public sealed class AppServerChangeException(string appName) : InvalidOperationException($"{appName} already runs on another server, and a new version goes to the same one. Publish it as a new app to run it somewhere else.")
{
    public string AppName { get; } = appName;
}
