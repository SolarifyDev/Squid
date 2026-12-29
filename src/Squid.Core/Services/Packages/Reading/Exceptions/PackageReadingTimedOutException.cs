namespace Squid.Core.Services.Packages.Reading.Exceptions;

public sealed class PackageReadingTimedOutException(string packageId, string version, TimeSpan limit) : InvalidOperationException($"Version {version} of package '{packageId}' could not be read within {limit.TotalSeconds:0} seconds")
{
    public string PackageId { get; } = packageId;

    public string Version { get; } = version;
}
