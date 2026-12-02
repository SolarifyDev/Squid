using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Commands.Teams;
using Squid.Message.Models.Teams;

namespace Squid.Core.Mappings;

public class TeamMapping : Profile
{
    public TeamMapping()
    {
        CreateMap<Team, TeamDto>();
        CreateMap<CreateTeamCommand, Team>();

        // A team stays in the space it was created in (0 for a team shared by every space), whatever space the update names.
        CreateMap<UpdateTeamCommand, Team>()
            .ForMember(dest => dest.SpaceId, opt => opt.Ignore());

        CreateMap<TeamMember, TeamMemberDto>();
    }
}
