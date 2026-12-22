namespace Squid.Core.Settings.LiveEvents;

/// <summary>Tunables of following long work live. Code defaults; an optional <c>LiveEvents</c> section overrides them. A value of zero or less falls back to its default.</summary>
public class LiveEventSetting : IConfigurationSetting
{
    public const int DefaultFallbackReadMilliseconds = 2_000;
    public const int DefaultMinReadGapMilliseconds = 100;
    public const int DefaultRememberedLines = 2_000;
    public const int DefaultViewerQueueKilobytes = 4_096;
    public const int DefaultStreamsPerPerson = 20;
    public const int DefaultKeepAliveMilliseconds = 15_000;
    public const int DefaultAccessCheckMilliseconds = 30_000;

    public LiveEventSetting() { }

    public LiveEventSetting(IConfiguration configuration)
    {
        configuration.GetSection("LiveEvents").Bind(this);
    }

    /// <summary>How long a followed piece of work goes unread when nobody says it changed. Only this keeps it current while Redis is down and another server does the work.</summary>
    public int FallbackReadMilliseconds { get; set; } = DefaultFallbackReadMilliseconds;

    /// <summary>The shortest time between two reads of the same work, so a burst of changes is read together.</summary>
    public int MinReadGapMilliseconds { get; set; } = DefaultMinReadGapMilliseconds;

    /// <summary>How many of its last lines a server remembers of a followed piece of work: what a new or returning reader is given without a database read.</summary>
    public int RememberedLines { get; set; } = DefaultRememberedLines;

    /// <summary>How much may wait for one reader who does not keep up; beyond that it gets a new snapshot instead.</summary>
    public int ViewerQueueKilobytes { get; set; } = DefaultViewerQueueKilobytes;

    /// <summary>How many streams one person may have open on one server.</summary>
    public int StreamsPerPerson { get; set; } = DefaultStreamsPerPerson;

    /// <summary>How long a stream may be silent before it is filled with a comment.</summary>
    public int KeepAliveMilliseconds { get; set; } = DefaultKeepAliveMilliseconds;

    /// <summary>How often an open stream asks again whether its reader may still read the work, give or take a quarter.</summary>
    public int AccessCheckMilliseconds { get; set; } = DefaultAccessCheckMilliseconds;

    internal TimeSpan FallbackRead => TimeSpan.FromMilliseconds(Positive(FallbackReadMilliseconds, DefaultFallbackReadMilliseconds));

    internal TimeSpan MinReadGap => TimeSpan.FromMilliseconds(Positive(MinReadGapMilliseconds, DefaultMinReadGapMilliseconds));

    internal int LineLimit => Positive(RememberedLines, DefaultRememberedLines);

    internal long QueueLimit => 1024L * Positive(ViewerQueueKilobytes, DefaultViewerQueueKilobytes);

    public int StreamLimit => Positive(StreamsPerPerson, DefaultStreamsPerPerson);

    public TimeSpan KeepAlive => TimeSpan.FromMilliseconds(Positive(KeepAliveMilliseconds, DefaultKeepAliveMilliseconds));

    public TimeSpan AccessCheck => TimeSpan.FromMilliseconds(Positive(AccessCheckMilliseconds, DefaultAccessCheckMilliseconds));

    private static int Positive(int value, int fallback) => value > 0 ? value : fallback;
}
