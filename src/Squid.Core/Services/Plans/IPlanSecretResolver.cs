using Squid.Message.Models.Plans;
using Squid.Message.Models.Secrets;

namespace Squid.Core.Services.Plans;

/// <summary>
/// What a plan needs of secret slots, always as the calling person and the key they call with: ask for a slot bound to one field, find one
/// this caller asked for that field, link to the page a person enters it on, and, when an operation runs, the value a marker stands for there.
/// </summary>
public interface IPlanSecretResolver : IScopedDependency
{
    /// <summary>
    /// A new slot for the target; <see cref="Squid.Core.Services.Secrets.Exceptions.SecretSlotLimitReachedException"/> when too many wait already.
    /// </summary>
    Task<SecretSlotDto> AskAsync(SecretSlotAsk ask, CancellationToken ct);

    /// <summary>The slot when this caller asked for it in this space for this very target, whatever its state; null otherwise.</summary>
    Task<SecretSlotDto> FindAsync(string slotId, int spaceId, SecretSlotTarget target, CancellationToken ct);

    string FillUrl(string slotId);

    /// <summary>Whether the site's value can be had when the plan applies: a generated one always, a slot when this plan can take it.</summary>
    Task<bool> IsUsableAsync(PlanSecretSite site, SecretSlotUse use, CancellationToken ct);

    /// <summary>The value the site stands for in operation <paramref name="operationIndex"/>; refuses one it cannot give.</summary>
    Task<string> ValueOfAsync(PlanSecretSite site, SecretSlotUse use, int operationIndex, CancellationToken ct);

    /// <summary>Clears the values the plan used, once it applied.</summary>
    Task ReleaseAsync(string planId, CancellationToken ct);
}
