using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.LifeCycle;

[RequiresPermission(Permission.LifecycleEdit)]
[MessageSummary("Update a lifecycle and its phases.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateLifeCycleCommand : ICommand, ISpaceAssignable
{
    [ResourceScope(ResourceKind.Lifecycle)]
    public int Id { get; set; }
    public CreateOrUpdateLifeCycleModel LifecyclePhase { get; set; }
    int? ISpaceScoped.SpaceId => LifecyclePhase?.Lifecycle?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (LifecyclePhase?.Lifecycle != null) LifecyclePhase.Lifecycle.SpaceId = spaceId; }
}

public class UpdateLifeCycleResponse : SquidResponse<UpdateLifeCycleResponseData>
{
}

public class UpdateLifeCycleResponseData
{
    public LifecycleDetailDto LifecyclePhase { get; set; }
}