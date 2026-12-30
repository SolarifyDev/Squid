using Squid.Message.Models.LiveEvents;

namespace Squid.Message.Models.Apps;

/// <summary>What one event of a run's stream carries (<see cref="LiveEventNames"/>).</summary>
public class AppSetupLiveUpdateDto
{
    /// <summary>Snapshots only.</summary>
    public bool? Resumed { get; set; }

    /// <summary>The run as <c>GET /api/v2/apps/setups/{setupId}</c> answers it; left out of an event in which it did not change.</summary>
    public AppSetupDto State { get; set; }

    /// <summary>An <c>ended</c> event only: one of <see cref="LiveEndReasons"/>.</summary>
    public string Reason { get; set; }
}
