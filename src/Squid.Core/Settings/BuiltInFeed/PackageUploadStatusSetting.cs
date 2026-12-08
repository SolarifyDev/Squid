namespace Squid.Core.Settings.BuiltInFeed;

/// <summary>Tunables of a package upload ticket's status and its wait (<c>WaitPackageUploadRequest</c>). Code defaults only.</summary>
public class PackageUploadStatusSetting : IConfigurationSetting
{
    public const int DefaultPollIntervalMilliseconds = 1000;

    /// <summary>How often a waiting call reads the ticket's record again. Each read is one short query; no connection is held in between.</summary>
    public int PollIntervalMilliseconds { get; set; } = DefaultPollIntervalMilliseconds;

    public const int DefaultInterruptedAfterExpiryMinutes = 15;

    /// <summary>
    /// How long past its ticket's expiry an upload may still be running before its status reads it as interrupted (failed, expired): an upload
    /// that started in time may finish late, but one whose server died never clears its mark.
    /// </summary>
    public int InterruptedAfterExpiryMinutes { get; set; } = DefaultInterruptedAfterExpiryMinutes;
}
