namespace Squid.Core.Settings.BuiltInFeed;

/// <summary>How much of a stored package may be read as text at once. Code defaults only.</summary>
public class PackageReadingSetting : IConfigurationSetting
{
    /// <summary>The largest package that is read at all: it is copied to a file on this server first.</summary>
    public long MaxPackageBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>The most that is unpacked of a package to get to its files.</summary>
    public long MaxUnpackedBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    public TimeSpan MaxTime { get; set; } = TimeSpan.FromSeconds(60);

    public int MaxNames { get; set; } = 2000;

    public int MaxFiles { get; set; } = 40;

    public int MaxFileBytes { get; set; } = 64 * 1024;

    public int MaxTotalBytes { get; set; } = 512 * 1024;
}
