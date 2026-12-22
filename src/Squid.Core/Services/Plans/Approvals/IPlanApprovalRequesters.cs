using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.AiAgents;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Approvals;

/// <summary>Who is asking for the plan a person is asked to approve: read from how the call came in, never from anything the caller declares.</summary>
public interface IPlanApprovalRequesters : IScopedDependency
{
    /// <summary>The caller origin and its label: "Squid assistant" for the assistant, the API key's name when a key made the call (never the key), else no label (a person).</summary>
    Task<PlanApprovalRequesterDto> CurrentAsync(int? apiKeyId, CancellationToken ct);
}

/// <inheritdoc cref="IPlanApprovalRequesters"/>
public sealed class PlanApprovalRequesters(ICallerOriginAccessor origin, IRepository repository) : IPlanApprovalRequesters
{
    public const string AssistantLabel = "Squid assistant";

    public async Task<PlanApprovalRequesterDto> CurrentAsync(int? apiKeyId, CancellationToken ct)
    {
        var current = origin.Current;

        return new PlanApprovalRequesterDto { Origin = current, Label = await LabelAsync(current, apiKeyId, ct).ConfigureAwait(false) };
    }

    private async Task<string> LabelAsync(CallerOrigin current, int? apiKeyId, CancellationToken ct)
    {
        if (current == CallerOrigin.Assistant) return AssistantLabel;

        if (apiKeyId is not { } keyId) return null;

        var names = await repository.QueryNoTracking<UserAccountApiKey>(k => k.Id == keyId).Select(k => k.Description).ToListAsync(ct).ConfigureAwait(false);

        return string.IsNullOrWhiteSpace(names.FirstOrDefault()) ? $"API key {keyId}" : names[0];
    }
}
