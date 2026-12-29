namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>The app was deployed again after the caller last looked: publishing now would undo what somebody else just did.</summary>
public sealed class AppPublishedMeanwhileException(string version) : InvalidOperationException($"Version {version} was published in the meantime, so nothing was published over it.")
{
    public string Version { get; } = version;
}
