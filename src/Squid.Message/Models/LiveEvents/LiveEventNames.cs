namespace Squid.Message.Models.LiveEvents;

/// <summary>
/// The events of a stream that follows one piece of long work, the same for every kind of work. The first is a <see cref="Snapshot"/>; each later one carries only what changed, to be merged into what the reader holds: items
/// by their <c>id</c>, lines by <c>id</c> and in <c>sequenceNumber</c> order. An event's SSE <c>id</c> is the number of the last line the reader has been sent: given back as <c>after</c>, any server continues from there.
/// </summary>
public static class LiveEventNames
{
    /// <summary>The work as it is now. Its <c>resumed</c> says what to do with what you hold: true, keep it and add the lines, which follow your cursor; false, replace all of it.</summary>
    public const string Snapshot = "snapshot";

    /// <summary>What changed since the event before.</summary>
    public const string Change = "change";

    /// <summary>The last change: the work is done, every line has been sent, and the stream closes.</summary>
    public const string Finished = "finished";

    /// <summary>The stream closes although the work is not done. Its <c>reason</c> is one of <see cref="LiveEndReasons"/>.</summary>
    public const string Ended = "ended";
}

/// <summary>Why a stream closed before the work was done.</summary>
public static class LiveEndReasons
{
    /// <summary>The account, sign-in, key or permission the stream was opened with no longer allows reading the work; opening it again the same way is refused.</summary>
    public const string Access = "access";

    /// <summary>This server is stopping, or could not find out whether you may still read the work. Open the stream again with your cursor, after a short random wait.</summary>
    public const string Reconnect = "reconnect";
}
