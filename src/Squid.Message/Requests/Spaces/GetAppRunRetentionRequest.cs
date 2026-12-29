using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Message.Requests.Spaces;

/// <summary>How long a space keeps the finished runs that published its apps. <c>Default</c> when nobody chose: 30 days.</summary>
[RequiresPermission(Permission.SpaceView)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Get how long a space keeps the finished runs that published its apps.")]
public class GetAppRunRetentionRequest : IRequest
{
    [LocatesSpace]
    public int SpaceId { get; set; }
}

public class GetAppRunRetentionResponse : SquidResponse<RunbookRunRetentionPolicy>
{
}
