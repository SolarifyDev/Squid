using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.LifeCycle;

[RequiresPermission(Permission.LifecycleCreate)]
[SpaceLevelResource("lifecycles are shared by projects across the space")]
[MessageSummary("Create a lifecycle in the current space.")]
[ChangeRisk(ChangeRisk.Medium)]
public class CreateLifeCycleCommand : ICommand, ISpaceAssignable
{
    public CreateOrUpdateLifeCycleModel LifecyclePhase { get; set; }
    int? ISpaceScoped.SpaceId => LifecyclePhase?.Lifecycle?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (LifecyclePhase?.Lifecycle != null) LifecyclePhase.Lifecycle.SpaceId = spaceId; }
}

public class CreateLifeCycleResponse : SquidResponse<CreateLifeCycleResponseData>
{
}

public class CreateLifeCycleResponseData
{
    public LifecycleDetailDto LifecyclePhase { get; set; }
}