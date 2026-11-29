namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>The version exists, but it was an ephemeral upload whose file was removed after its deployments ended. Uploading the same file again restores it.</summary>
public sealed class BuiltInPackageNoLongerStoredException(string packageId, string version) : InvalidOperationException(Describe(packageId, version))
{
    public string PackageId { get; } = packageId;

    public string Version { get; } = version;

    public static string Describe(string packageId, string version) => $"Version {version} of package '{packageId}' is no longer stored: its file was removed after its deployments ended. Upload the same file again as version {version} to deploy it.";
}
