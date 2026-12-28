namespace Squid.Core.Services.Packages.Reading.Exceptions;

/// <summary>The version holds another file than the one that was asked about: it was uploaded again in the meantime.</summary>
public sealed class PackageContentChangedException(string packageId, string version) : InvalidOperationException($"Version {version} of package '{packageId}' holds another file by now")
{
    public string PackageId { get; } = packageId;

    public string Version { get; } = version;
}
