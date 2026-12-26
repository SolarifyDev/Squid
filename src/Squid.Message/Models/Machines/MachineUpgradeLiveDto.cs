using Squid.Message.Requests.Machines;

namespace Squid.Message.Models.Machines;

/// <summary>What a machine reported of its latest agent upgrade: the data of a <c>snapshot</c> event, to be shown instead of whatever came before.</summary>
public class MachineUpgradeLiveDto
{
    /// <summary>Always false: replace what you hold.</summary>
    public bool Resumed { get; set; }

    /// <summary>The steps of the upgrade, oldest first.</summary>
    public List<UpgradeEventDto> Events { get; set; } = [];

    /// <summary>The upgrade script's own log, at most its last 50 KB.</summary>
    public string Log { get; set; } = string.Empty;
}
