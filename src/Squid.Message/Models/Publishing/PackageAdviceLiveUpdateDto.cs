using Squid.Message.Models.LiveEvents;

namespace Squid.Message.Models.Publishing;

/// <summary>What one event of the stream of a question carries (<see cref="LiveEventNames"/>).</summary>
public class PackageAdviceLiveUpdateDto
{
    /// <summary>Snapshots only.</summary>
    public bool? Resumed { get; set; }

    /// <summary>Left out of an event in which it did not change.</summary>
    public PackageAdviceLiveStateDto State { get; set; }

    /// <summary>An <c>ended</c> event only: one of <see cref="LiveEndReasons"/>.</summary>
    public string Reason { get; set; }
}
