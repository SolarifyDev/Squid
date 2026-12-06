using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.Deployments.Channel;

namespace Squid.Core.Mappings;

public class ChannelMapping : Profile
{
    public ChannelMapping()
    {
        CreateMap<Channel, ChannelDto>().ReverseMap();

        // A new channel takes the model's space; a stored one stays in the space it was created in, whatever space an update names.
        CreateMap<CreateOrUpdateChannelModel, Channel>()
            .ForMember(dest => dest.Id, opt => opt.Ignore())
            .ForMember(dest => dest.SpaceId, opt => opt.Condition((_, dest) => dest.SpaceId == 0));
    }
}