using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Models.Deployments.Environment;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Mappings;

public class EnvironmentMapping : Profile
{
    public EnvironmentMapping()
    {
        CreateMap<Environment, EnvironmentDto>();
        // Protection is changed only by UpdateEnvironmentProtectionCommand.
        CreateMap<EnvironmentDto, Environment>()
            .ForMember(dest => dest.IsProtected, opt => opt.Ignore());

        CreateMap<CreateEnvironmentCommand, Environment>();

        // An environment stays in the space it was created in, whatever space the update names.
        CreateMap<UpdateEnvironmentCommand, Environment>()
            .ForMember(dest => dest.SpaceId, opt => opt.Ignore());
    }
}
