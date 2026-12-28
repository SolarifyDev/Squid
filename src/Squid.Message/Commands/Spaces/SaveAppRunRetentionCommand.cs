using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Message.Commands.Spaces;

/// <summary>Chooses how long a space keeps the finished runs that published its apps. What is over a shorter limit is deleted at the next clean-up, once a day; apps, versions, deployments and tasks stay.</summary>
[RequiresPermission(Permission.SpaceEdit)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Set how long a space keeps the finished runs that published its apps.")]
[ChangeRisk(ChangeRisk.High)]
public class SaveAppRunRetentionCommand : ICommand
{
    [LocatesSpace]
    public int SpaceId { get; set; }

    /// <summary><c>Forever</c>, the last <c>Runs</c> of each app, or <c>Days</c>. <c>Default</c> goes back to 30 days.</summary>
    public RunbookRunRetentionMode? Mode { get; set; }

    /// <summary>How many runs of each app, or how many days; left out for the other modes.</summary>
    public int? Quantity { get; set; }
}

public class SaveAppRunRetentionResponse : SquidResponse<RunbookRunRetentionPolicy>
{
}
