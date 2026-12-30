namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>The version is there and no release uses it, but it is not one the caller has just uploaded through the app.</summary>
public sealed class AppVersionNotDeletableException(string appName, string version) : InvalidOperationException($"Version {version} of {appName} cannot be deleted here: only the newest version can, by the person who uploaded it here within the last hour.")
{
    public string AppName { get; } = appName;

    public string Version { get; } = version;
}
