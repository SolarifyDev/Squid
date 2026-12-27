using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>A version could not be deleted or overwritten because a release that uses it was still being made after a few seconds.</summary>
public sealed class PackageVersionBusyException(string packageId, string version) : InvalidOperationException($"Version {version} of package '{packageId}' is being used by a release that is being made right now; try again in a moment"), IResourceConflictException
{
    public string PackageId { get; } = packageId;

    public string Version { get; } = version;
}
