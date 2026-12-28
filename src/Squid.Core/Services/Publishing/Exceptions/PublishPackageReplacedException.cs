namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>The version was uploaded again with another file after it was chosen: publishing it now would put something online that nobody chose.</summary>
public sealed class PublishPackageReplacedException(string packageId, string version) : InvalidOperationException($"Version {version} of {packageId} was uploaded again with another file after this publish was started, so it was not published. Publish it again to publish the new file.")
{
    public string PackageId { get; } = packageId;

    public string Version { get; } = version;
}
