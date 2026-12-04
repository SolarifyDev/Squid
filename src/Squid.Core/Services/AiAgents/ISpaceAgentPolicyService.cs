using Squid.Message.Commands.AiAgents;
using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>What AI agents may do in a space: its own setting where it has one, the server defaults (<c>AgentPolicySetting</c>) otherwise.</summary>
public interface ISpaceAgentPolicyService : IScopedDependency
{
    /// <summary>The policy that applies in <paramref name="spaceId"/> now; the server defaults for no space (null or 0) or a space that sets nothing.</summary>
    Task<SpaceAgentPolicyDto> GetAsync(int? spaceId, CancellationToken ct);

    /// <summary>The policy that applies now in each of <paramref name="spaceIds"/> (its own, or the defaults), in one query, ordered by space id.</summary>
    Task<IReadOnlyList<SpaceAgentPolicyDto>> GetManyAsync(IReadOnlyCollection<int> spaceIds, CancellationToken ct);

    /// <summary>
    /// The strictest policy among <paramref name="spaceIds"/> (each space's own, or the defaults): the access that refuses the most, and a Medium
    /// change through a plan when any of them requires one. The server defaults when there is no space.
    /// </summary>
    Task<SpaceAgentPolicyDto> GetStrictestAsync(IReadOnlyCollection<int> spaceIds, CancellationToken ct);

    /// <summary>Sets the space's policy; a change is recorded as a SpaceAgentPolicyChanged event, a repeat of the current values changes and records nothing.</summary>
    Task<SpaceAgentPolicyDto> UpdateAsync(UpdateSpaceAgentPolicyCommand command, CancellationToken ct);
}
