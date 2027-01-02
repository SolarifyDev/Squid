namespace Squid.Core.Settings.ExternalFeeds;

/// <summary>Limits for reading external package feeds. Code defaults; an optional <c>ExternalFeed</c> section overrides them.</summary>
public class ExternalFeedSetting : IConfigurationSetting
{
    public const string SectionName = "ExternalFeed";
    public const int DefaultHelmMaxIndexBytes = 32 * 1024 * 1024;
    public const int MinHelmIndexBytes = 1024;
    public const int MaxHelmIndexBytesHardLimit = 128 * 1024 * 1024;

    private int _helmMaxIndexBytes = DefaultHelmMaxIndexBytes;

    public ExternalFeedSetting() { }

    public ExternalFeedSetting(IConfiguration configuration)
    {
        configuration.GetSection(SectionName).Bind(this);
    }

    /// <summary>Maximum decompressed bytes a trigger reads from a Helm <c>index.yaml</c>. Values &lt;= 0 are ignored; positive values are clamped to [1 KB, 128 MB].</summary>
    public int HelmMaxIndexBytes
    {
        get => _helmMaxIndexBytes;
        set
        {
            if (value > 0)
                _helmMaxIndexBytes = Math.Clamp(value, MinHelmIndexBytes, MaxHelmIndexBytesHardLimit);
        }
    }
}
