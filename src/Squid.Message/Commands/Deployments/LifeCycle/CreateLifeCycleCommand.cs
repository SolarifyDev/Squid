using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.LifeCycle;

[RequiresPermission(Permission.LifecycleCreate)]
[SpaceLevelResource("lifecycles are shared by projects across the space")]
public class CreateLifeCycleCommand : ICommand, ISpaceScoped
{
    public CreateOrUpdateLifeCycleModel LifecyclePhase { get; set; }
    int? ISpaceScoped.SpaceId => LifecyclePhase?.Lifecycle?.SpaceId;
}

public class CreateLifeCycleResponse : SquidResponse<CreateLifeCycleResponseData>
{
}

public class CreateLifeCycleResponseData
{
    public LifecycleDetailDto LifecyclePhase { get; set; }
}