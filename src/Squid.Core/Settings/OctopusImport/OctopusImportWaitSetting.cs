namespace Squid.Core.Settings.OctopusImport;

/// <summary>Tunables of the wait for an Octopus import (<c>WaitOctopusImportRequest</c>). Code defaults only.</summary>
public class OctopusImportWaitSetting : IConfigurationSetting
{
    public const int DefaultReadGapMilliseconds = 500;

    /// <summary>The shortest time between two reads of one session for all of its owner's calls that wait for it on this server.</summary>
    public int ReadGapMilliseconds { get; set; } = DefaultReadGapMilliseconds;

    public const int DefaultInServerWaitMinutes = 10;

    /// <summary>The longest one call waits for the in-product assistant, whose calls run in the server and have no HTTP time limit.</summary>
    public int InServerWaitMinutes { get; set; } = DefaultInServerWaitMinutes;

    public const int DefaultMaxProblems = 20;

    /// <summary>The first problems an answer carries.</summary>
    public int MaxProblems { get; set; } = DefaultMaxProblems;
}
