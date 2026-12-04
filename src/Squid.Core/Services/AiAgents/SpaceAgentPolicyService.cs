using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.AiAgents;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Settings.AiAgents;
using Squid.Message.Commands.AiAgents;
using Squid.Message.Constants;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.AiAgents;

public sealed class SpaceAgentPolicyService(IRepository repository, SquidDbContext db, IUnitOfWork unitOfWork, IEventService events, ICurrentUser currentUser, AgentPolicySetting defaults) : ISpaceAgentPolicyService
{
    // One statement, so two first saves of a space at once both land (the later wins) instead of one failing on the primary key.
    private const string UpsertSql = """
        INSERT INTO space_agent_policy (space_id, agent_access, medium_risk_mode, created_date, created_by, last_modified_date, last_modified_by)
        VALUES ({0}, {1}, {2}, now(), {3}, now(), {3})
        ON CONFLICT (space_id) DO UPDATE SET agent_access = EXCLUDED.agent_access, medium_risk_mode = EXCLUDED.medium_risk_mode, last_modified_date = now(), last_modified_by = EXCLUDED.last_modified_by
        """;

    public async Task<SpaceAgentPolicyDto> GetAsync(int? spaceId, CancellationToken ct)
    {
        var stored = spaceId is > 0 ? await ReadAsync(spaceId.Value, ct).ConfigureAwait(false) : null;

        return ToDto(spaceId ?? 0, stored);
    }

    public async Task<IReadOnlyList<SpaceAgentPolicyDto>> GetManyAsync(IReadOnlyCollection<int> spaceIds, CancellationToken ct)
    {
        var ids = spaceIds.Where(id => id > 0).Distinct().Order().ToList();
        var stored = ids.Count == 0 ? new List<SpaceAgentPolicy>() : await repository.QueryNoTracking<SpaceAgentPolicy>(p => ids.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false);

        return ids.Select(id => ToDto(id, stored.FirstOrDefault(p => p.Id == id))).ToList();
    }

    public async Task<SpaceAgentPolicyDto> GetStrictestAsync(IReadOnlyCollection<int> spaceIds, CancellationToken ct)
    {
        var policies = await GetManyAsync(spaceIds, ct).ConfigureAwait(false);

        return policies.DefaultIfEmpty(ToDto(0, null)).MinBy(Leniency);
    }

    public async Task<SpaceAgentPolicyDto> UpdateAsync(UpdateSpaceAgentPolicyCommand command, CancellationToken ct)
    {
        var spaceId = command.SpaceId ?? 0;
        var before = ToDto(spaceId, await ReadAsync(spaceId, ct).ConfigureAwait(false));

        if (!before.IsDefault && before.AgentAccess == command.AgentAccess && before.MediumRiskMode == command.MediumRiskMode) return before;

        await db.Database.ExecuteSqlRawAsync(UpsertSql, [spaceId, (short)command.AgentAccess, (short)command.MediumRiskMode, currentUser?.Id ?? CurrentUsers.InternalUser.Id], ct).ConfigureAwait(false);
        await events.RecordAsync(ChangedEvent(spaceId, before, command), ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        return ToDto(spaceId, await ReadAsync(spaceId, ct).ConfigureAwait(false));
    }

    private Task<SpaceAgentPolicy> ReadAsync(int spaceId, CancellationToken ct) => repository.QueryNoTracking<SpaceAgentPolicy>(p => p.Id == spaceId).SingleOrDefaultAsync(ct);

    // Lower is stricter: access by how much it refuses, then a Medium change through a plan before one sent directly.
    private static (int, int) Leniency(SpaceAgentPolicyDto policy) => (-(short)policy.AgentAccess, policy.MediumRiskMode == MediumRiskMode.Plan ? 0 : 1);

    private SpaceAgentPolicyDto ToDto(int spaceId, SpaceAgentPolicy stored) => new()
    {
        SpaceId = spaceId,
        AgentAccess = stored?.AgentAccess ?? defaults.DefaultAgentAccess,
        MediumRiskMode = stored?.MediumRiskMode ?? defaults.DefaultMediumRiskMode,
        IsDefault = stored == null,
        LastModifiedDate = stored?.LastModifiedDate,
        LastModifiedBy = stored?.LastModifiedBy
    };

    // Who may act in the space is a governance decision with its own category, so the history can single it out.
    private static RecordEventRequest ChangedEvent(int spaceId, SpaceAgentPolicyDto before, UpdateSpaceAgentPolicyCommand command) => new()
    {
        Category = EventCategory.SpaceAgentPolicyChanged,
        SpaceId = spaceId,
        DocumentId = spaceId,
        References = new DocumentEventReferences
        {
            DocumentType = "SpaceAgentPolicy",
            DocumentId = spaceId,
            Changes = [Change(nameof(SpaceAgentPolicyDto.AgentAccess), before.AgentAccess, command.AgentAccess), Change(nameof(SpaceAgentPolicyDto.MediumRiskMode), before.MediumRiskMode, command.MediumRiskMode)]
        }
    };

    private static DocumentFieldChange Change<T>(string field, T before, T after) => new() { Field = field, OldValue = before.ToString(), NewValue = after.ToString() };
}
