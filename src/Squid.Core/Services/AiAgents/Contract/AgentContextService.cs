using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Spaces;
using Squid.Core.Settings.Server;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Spaces;

namespace Squid.Core.Services.AiAgents.Contract;

/// <summary>
/// The caller is described as audit events describe it (<see cref="IRequestProvenanceAccessor"/>: the key that is the principal's primary
/// identity, and the origin), its key kind read off that identity; its spaces are the ones the membership gate lets it name in
/// <c>X-Space-Id</c>, each with the agent policy that applies there now. A fixed number of queries, whatever the number of spaces.
/// </summary>
public sealed class AgentContextService(ICurrentUser currentUser, IRequestProvenanceAccessor provenance, IHttpContextAccessor httpContextAccessor, AgentContextSpaces spaces, ServerUrlSetting serverUrl) : IAgentContextService
{
    private static readonly string ServerVersion = typeof(AgentContextService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? typeof(AgentContextService).Assembly.GetName().Version?.ToString();

    public async Task<AgentContextDto> GetAsync(CancellationToken ct)
    {
        var callerSpaces = await LoadCallerSpacesAsync(ct).ConfigureAwait(false);

        return new AgentContextDto { AgentContractVersion = AgentContextDto.CurrentContractVersion, ServerVersion = ServerVersion, ServerUrl = serverUrl.ExternalUrl, Caller = DescribeCaller(), Spaces = callerSpaces, DefaultSpaceId = DefaultSpaceOf(callerSpaces) };
    }

    private AgentCallerDto DescribeCaller()
    {
        var current = provenance.Current;

        return new AgentCallerDto { UserId = currentUser.Id, UserName = currentUser.Name, ApiKeyId = current.ApiKeyId, ApiKeyKind = current.ApiKeyId == null ? null : KeyKind(), Origin = current.Origin };
    }

    private ApiKeyKind? KeyKind() => Enum.TryParse<ApiKeyKind>((httpContextAccessor?.HttpContext?.User.Identity as ClaimsIdentity)?.FindFirst(SquidClaimTypes.ApiKeyKind)?.Value, out var kind) ? kind : null;

    private async Task<List<AgentSpaceDto>> LoadCallerSpacesAsync(CancellationToken ct)
    {
        if (currentUser.Id is not { } userId) return [];

        var all = await spaces.Spaces.GetAllAsync(ct).ConfigureAwait(false);
        var memberOf = await spaces.Membership.GetMemberSpaceIdsAsync(userId, all.Select(s => s.Id).ToList(), ct).ConfigureAwait(false);
        var policies = await spaces.Policies.GetManyAsync(memberOf, ct).ConfigureAwait(false);

        return policies.Select(p => ToSpace(all.First(s => s.Id == p.SpaceId), p)).ToList();
    }

    private static AgentSpaceDto ToSpace(SpaceDto space, SpaceAgentPolicyDto policy) => new() { Id = space.Id, Name = space.Name, Slug = space.Slug, Policy = policy };

    private int? DefaultSpaceOf(List<AgentSpaceDto> callerSpaces) => int.TryParse(httpContextAccessor?.HttpContext?.Request.Headers[SpaceScopeHeaders.SpaceId].FirstOrDefault(), out var id) && callerSpaces.Any(s => s.Id == id) ? id : null;
}

/// <summary>What the agent context reads the caller's spaces from: the spaces, who is a member of which, and the agent policy of each.</summary>
public sealed class AgentContextSpaces(ISpaceService spaces, ISpaceMembershipResolver membership, ISpaceAgentPolicyService policies) : IScopedDependency
{
    public ISpaceService Spaces { get; } = spaces;

    public ISpaceMembershipResolver Membership { get; } = membership;

    public ISpaceAgentPolicyService Policies { get; } = policies;
}
