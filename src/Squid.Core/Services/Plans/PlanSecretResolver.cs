using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Secrets;
using Squid.Core.Settings.Server;
using Squid.Message.Constants;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Secrets;

namespace Squid.Core.Services.Plans;

public sealed class PlanSecretResolver(ISecretSlotService slots, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, ServerUrlSetting serverUrl) : IPlanSecretResolver
{
    public Task<SecretSlotDto> AskAsync(SecretSlotAsk ask, CancellationToken ct) => slots.AskAsync(Caller(), ask, ct);

    public Task<SecretSlotDto> FindAsync(string slotId, int spaceId, SecretSlotTarget target, CancellationToken ct) => slots.FindAsync(new SecretSlotUse(slotId, Caller(), spaceId, target, null), ct);

    public string FillUrl(string slotId) => SecretSlotPages.FillUrl(serverUrl.ExternalUrl, slotId);

    public async Task<bool> IsUsableAsync(PlanSecretSite site, SecretSlotUse use, CancellationToken ct)
    {
        if (site.Source == PlanSecrets.Generate) return true;

        return site.Source != PlanSecrets.New && await slots.IsUsableAsync(Using(site, use), ct).ConfigureAwait(false);
    }

    public async Task<string> ValueOfAsync(PlanSecretSite site, SecretSlotUse use, int operationIndex, CancellationToken ct)
    {
        if (site.Source == PlanSecrets.New)
            throw new PlanOperationRejectedException(PlanIssueCodes.SecretNeeded, $"{site.Field} still asks for a new secret; preview the plan again with the slot it was given");

        var value = site.Source == PlanSecrets.Generate ? await slots.GenerateValueAsync(Using(SecretSlotService.GeneratedId(use.PlanId, operationIndex, site.Field), use), ct).ConfigureAwait(false) : await slots.TakeValueAsync(Using(site, use), ct).ConfigureAwait(false);

        return value ?? throw Unavailable(site);
    }

    public Task ReleaseAsync(string planId, CancellationToken ct) => slots.ReleaseValuesAsync(planId, ct);

    private SecretSlotUse Using(PlanSecretSite site, SecretSlotUse use) => Using(site.Source, use);

    private SecretSlotUse Using(string slotId, SecretSlotUse use) => use with { SlotId = slotId, Caller = Caller() };

    private SecretSlotCaller Caller() => new(currentUser.Id ?? throw new PlanOperationRejectedException(PlanIssueCodes.SecretSlotUnavailable, "Only a signed-in person or their API key can use secret slots"), provenance.Current.ApiKeyId ?? 0);

    private static PlanOperationRejectedException Unavailable(PlanSecretSite site) => new(PlanIssueCodes.SecretSlotUnavailable, $"{site.Field} uses secret slot {site.Source}, which is not filled, expired, was used by another plan, or was not asked for this field by you in this space; ask for a new one with {{\"$secret\": \"new\"}}");
}
