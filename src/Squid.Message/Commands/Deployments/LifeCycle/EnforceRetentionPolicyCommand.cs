using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.LifeCycle;

[RequiresPermission(Permission.LifecycleEdit)]
[SpaceLevelResource("applies the space's retention policy across every project")]
public class EnforceRetentionPolicyCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class EnforceRetentionPolicyResponse : SquidResponse<EnforceRetentionPolicyResponseData>
{
}

public class EnforceRetentionPolicyResponseData
{
    public int ProjectCount { get; set; }
}
