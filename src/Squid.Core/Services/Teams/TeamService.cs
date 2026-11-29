using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Teams.Exceptions;
using Squid.Message.Commands.Teams;
using Squid.Message.Models.Teams;

namespace Squid.Core.Services.Teams;

public interface ITeamService : IScopedDependency
{
    Task<TeamDto> CreateAsync(CreateTeamCommand command, CancellationToken ct = default);
    Task<TeamDto> UpdateAsync(UpdateTeamCommand command, CancellationToken ct = default);
    Task DeleteAsync(int id, CancellationToken ct = default, int? spaceId = null);
    Task<TeamDto> GetByIdAsync(int id, CancellationToken ct = default, int? spaceId = null);
    Task<List<TeamDto>> GetAllBySpaceAsync(int spaceId, CancellationToken ct = default);
    Task AddMemberAsync(int teamId, int userId, CancellationToken ct = default, int? spaceId = null);
    Task RemoveMemberAsync(int teamId, int userId, CancellationToken ct = default, int? spaceId = null);
    Task<List<TeamMemberDto>> GetMembersAsync(int teamId, CancellationToken ct = default, int? spaceId = null);
}

public class TeamService(IMapper mapper, ITeamDataProvider teamDataProvider, IRepository repository, IScopedUserRoleDataProvider scopedUserRoleDataProvider) : ITeamService
{
    public async Task<TeamDto> CreateAsync(CreateTeamCommand command, CancellationToken ct = default)
    {
        var team = mapper.Map<Team>(command);

        await teamDataProvider.AddAsync(team, ct: ct).ConfigureAwait(false);

        return mapper.Map<TeamDto>(team);
    }

    public async Task<TeamDto> UpdateAsync(UpdateTeamCommand command, CancellationToken ct = default)
    {
        var team = await GetWritableTeamAsync(command.Id, command.SpaceId, ct).ConfigureAwait(false);

        if (team.IsBuiltIn)
            throw new TeamRuleConflictException("Cannot modify a built-in team");

        mapper.Map(command, team);

        await teamDataProvider.UpdateAsync(team, ct: ct).ConfigureAwait(false);

        return mapper.Map<TeamDto>(team);
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default, int? spaceId = null)
    {
        var team = await GetWritableTeamAsync(id, spaceId, ct).ConfigureAwait(false);

        if (team.IsBuiltIn)
            throw new TeamRuleConflictException("Cannot delete a built-in team");

        await CascadeDeleteTeamDependenciesAsync(id, ct).ConfigureAwait(false);
        await teamDataProvider.DeleteAsync(team, ct: ct).ConfigureAwait(false);
    }

    private async Task CascadeDeleteTeamDependenciesAsync(int teamId, CancellationToken ct)
    {
        var scopedRoles = await scopedUserRoleDataProvider.GetByTeamIdsAsync(new List<int> { teamId }, ct).ConfigureAwait(false);
        var scopedRoleIds = scopedRoles.Select(sr => sr.Id).ToList();

        if (scopedRoleIds.Count > 0)
        {
            await repository.ExecuteDeleteAsync<ScopedUserRoleProject>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<ScopedUserRoleEnvironment>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<ScopedUserRoleProjectGroup>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
        }

        await repository.ExecuteDeleteAsync<ScopedUserRole>(x => x.TeamId == teamId, ct).ConfigureAwait(false);
        await teamDataProvider.DeleteMembersByTeamIdAsync(teamId, ct).ConfigureAwait(false);
    }

    public async Task<TeamDto> GetByIdAsync(int id, CancellationToken ct = default, int? spaceId = null)
    {
        var team = await teamDataProvider.GetByIdAsync(id, ct, spaceId).ConfigureAwait(false);

        if (team == null)
            throw new TeamNotFoundException(id);

        return mapper.Map<TeamDto>(team);
    }

    public async Task<List<TeamDto>> GetAllBySpaceAsync(int spaceId, CancellationToken ct = default)
    {
        var teams = await teamDataProvider.GetAllBySpaceAsync(spaceId, ct).ConfigureAwait(false);

        return mapper.Map<List<TeamDto>>(teams);
    }

    public async Task AddMemberAsync(int teamId, int userId, CancellationToken ct = default, int? spaceId = null)
    {
        var team = await GetWritableTeamAsync(teamId, spaceId, ct).ConfigureAwait(false);

        if (team.IsBuiltIn && team.Name == "Everyone")
            throw new TeamRuleConflictException("Cannot manually add members to the Everyone team");

        await teamDataProvider.AddMemberAsync(new TeamMember { TeamId = teamId, UserId = userId }, ct: ct).ConfigureAwait(false);
    }

    public async Task RemoveMemberAsync(int teamId, int userId, CancellationToken ct = default, int? spaceId = null)
    {
        var team = await GetWritableTeamAsync(teamId, spaceId, ct).ConfigureAwait(false);

        if (team.IsBuiltIn && team.Name == "Everyone")
            throw new TeamRuleConflictException("Cannot manually remove members from the Everyone team");

        await teamDataProvider.RemoveMemberAsync(new TeamMember { TeamId = teamId, UserId = userId }, ct: ct).ConfigureAwait(false);
    }

    public async Task<List<TeamMemberDto>> GetMembersAsync(int teamId, CancellationToken ct = default, int? spaceId = null)
    {
        var team = await teamDataProvider.GetByIdAsync(teamId, ct, spaceId).ConfigureAwait(false);

        if (team == null)
            throw new TeamNotFoundException(teamId);

        var members = await repository.QueryNoTracking<TeamMember>(m => m.TeamId == teamId)
            .Join(repository.QueryNoTracking<UserAccount>(), m => m.UserId, u => u.Id, (m, u) => new TeamMemberDto
            {
                TeamId = m.TeamId,
                UserId = m.UserId,
                UserName = u.UserName,
                DisplayName = u.DisplayName
            })
            .ToListAsync(ct).ConfigureAwait(false);

        return members;
    }

    private async Task<Team> GetWritableTeamAsync(int teamId, int? spaceId, CancellationToken ct)
    {
        var team = await teamDataProvider.GetByIdAsync(teamId, ct, spaceId).ConfigureAwait(false);

        if (team == null || (spaceId.HasValue && team.SpaceId != spaceId.Value))
            throw new TeamNotFoundException(teamId);

        return team;
    }
}
