using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.Deployments.LifeCycle;

namespace Squid.Core.Mappings;

public class LifecycleMapping : Profile
{
    public LifecycleMapping()
    {
        CreateMap<Lifecycle, LifeCycleDto>().ReverseMap();
        CreateMap<LifecyclePhase, LifecyclePhaseDto>()
            .ForMember(x => x.AutomaticDeploymentTargetIds, x => x.Ignore())
            .ForMember(x => x.OptionalDeploymentTargetIds, x => x.Ignore());
        CreateMap<LifecyclePhaseDto, LifecyclePhase>();

        // A new lifecycle takes the model's space; a stored one stays in the space it was created in.
        CreateMap<LifeCycleModel, Lifecycle>()
            .ForMember(dest => dest.Id, opt => opt.Ignore())
            .ForMember(dest => dest.SpaceId, opt => opt.Condition((_, dest) => dest.SpaceId == 0));

        CreateMap<LifecyclePhaseModel, LifecyclePhase>()
            .ForMember(dest => dest.Id, opt => opt.Ignore())
            .ForMember(dest => dest.LifecycleId, opt => opt.Ignore());
    }
}
