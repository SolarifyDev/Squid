namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>A new app was asked for from a package that is already an app: publishing it would silently replace that app's running version. Without a name when the caller may not see that app.</summary>
public sealed class AppAlreadyExistsException(string packageId, string appName) : InvalidOperationException(appName == null ? $"The package {packageId} is already in use. Upload this one under another package name." : $"The package {packageId} is already the app {appName}. Publish a new version of that app, or upload this one under another package name.")
{
    public string PackageId { get; } = packageId;

    public string AppName { get; } = appName;
}
