namespace Squid.Message.Models.LiveEvents;

/// <summary>Where a stream begins.</summary>
public class LiveStreamQuery
{
    /// <summary>Your cursor, to go on from: the <c>id</c> of the last event you have. You get every line after it, once and in order. Leave it out for a first look.</summary>
    public long? After { get; set; }

    /// <summary>The most lines the first event may bring. Without <c>after</c> it has the last ones (200 unless you say otherwise). With <c>after</c>, when more lines than this followed, you start over with the last ones.</summary>
    public int? Tail { get; set; }
}
