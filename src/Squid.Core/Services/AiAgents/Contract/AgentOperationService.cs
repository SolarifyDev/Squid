using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.AiAgents;
using Squid.Message.Response;

namespace Squid.Core.Services.AiAgents.Contract;

/// <summary>
/// Searches <see cref="IOperationCatalog"/> with <see cref="OperationSearch"/>, best-effort for the caller: the permissions it holds are every one
/// any of its roles grants, in any space (all of them for a system administrator, whom authorization lets through everywhere).
/// </summary>
public sealed class AgentOperationService(IOperationCatalog catalog, ICurrentUser currentUser, IUserRoleService roles) : IAgentOperationService
{
    private static readonly IReadOnlySet<string> EveryPermission = Enum.GetNames<Permission>().ToHashSet(StringComparer.Ordinal);

    public async Task<PagedResult<AgentOperationDto>> SearchAsync(SearchOperationsRequest request, CancellationToken ct)
    {
        var held = await HeldPermissionsAsync(ct).ConfigureAwait(false);
        var visible = OperationSearch.Visible(catalog.Operations, held, request.Kind).Select(o => o.Operation);
        var ranked = OperationSearch.Rank(visible, request.Query);

        return new PagedResult<AgentOperationDto> { Items = ranked.Skip(request.Skip).Take(request.Take).ToList(), TotalCount = ranked.Count };
    }

    public AgentOperationDescriptionDto Describe(string operationId) => catalog.Describe(operationId);

    private async Task<IReadOnlySet<string>> HeldPermissionsAsync(CancellationToken ct)
    {
        if (currentUser.IsInternal) return EveryPermission;

        if (currentUser.Id is not { } userId) return new HashSet<string>();

        var held = (await roles.GetUserPermissionsAsync(userId, ct).ConfigureAwait(false)).Permissions.ToHashSet(StringComparer.Ordinal);

        return held.Contains(nameof(Permission.AdministerSystem)) ? EveryPermission : held;
    }
}
