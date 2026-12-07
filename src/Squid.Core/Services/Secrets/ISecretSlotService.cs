using Squid.Message.Models.Secrets;

namespace Squid.Core.Services.Secrets;

/// <summary>
/// Secret slots: a value a person enters on Squid's own page so it never passes through an AI agent, bound to the one field it may fill. A plan
/// asks for one (<see cref="AskAsync"/>), its owner enters the value (<see cref="SaveValueAsync"/>, stored encrypted, never answered back) and
/// the plan of the caller who asked uses it there, once (<see cref="TakeValueAsync"/>). A value the server generates for a plan is kept the same
/// way (<see cref="GenerateValueAsync"/>). Values are cleared once their plan applied, and expired slots are purged with theirs. A reveal slot goes
/// the other way: a value an AI agent's call produced is kept for the person (<see cref="KeepForRevealAsync"/>), who views it once
/// (<see cref="RevealAsync"/>); no plan ever takes it, and nobody fills it.
/// </summary>
public interface ISecretSlotService : IScopedDependency
{
    /// <summary>A new pending slot; <see cref="Exceptions.SecretSlotLimitReachedException"/> when the person has too many waiting already.</summary>
    Task<SecretSlotDto> AskAsync(SecretSlotCaller caller, SecretSlotAsk ask, CancellationToken ct);

    /// <summary>The slot when <paramref name="userId"/> owns it; otherwise <see cref="Exceptions.SecretSlotNotFoundException"/>.</summary>
    Task<SecretSlotDto> GetAsync(string slotId, int userId, CancellationToken ct);

    /// <summary>The slot when this caller asked for it in this space for this very target, whatever its state; null otherwise.</summary>
    Task<SecretSlotDto> FindAsync(SecretSlotUse use, CancellationToken ct);

    /// <summary>Whether the plan can take the slot's value now: filled and not expired, or already taken by this very plan.</summary>
    Task<bool> IsUsableAsync(SecretSlotUse use, CancellationToken ct);

    Task<SecretSlotDto> SaveValueAsync(string slotId, int userId, string value, CancellationToken ct);

    /// <summary>
    /// The value of the slot, taken by the plan with one conditional update: only one plan ever takes it, and the plan that did gets it again (a
    /// resumed plan). Null when it is not this caller's, space's or target's, not filled, expired, or taken by another plan.
    /// </summary>
    Task<string> TakeValueAsync(SecretSlotUse use, CancellationToken ct);

    /// <summary>
    /// A strong random value for the plan, made on its first use under the slot id <paramref name="use"/> names and read back after.
    /// </summary>
    Task<string> GenerateValueAsync(SecretSlotUse use, CancellationToken ct);

    /// <summary>Clears the values the plan used, once it applied: nothing is left to resume.</summary>
    Task<int> ReleaseValuesAsync(string planId, CancellationToken ct);

    /// <summary>Waits, up to <paramref name="timeout"/>, while any of the slots this person owns is still waiting to be filled.</summary>
    Task WaitWhilePendingAsync(IReadOnlyCollection<string> slotIds, int userId, TimeSpan timeout, CancellationToken ct);

    Task<int> PurgeAsync(CancellationToken ct);

    /// <summary>
    /// A new reveal slot holding <paramref name="value"/> (encrypted) for the person of <paramref name="caller"/> to view once. Saved with the
    /// unit of work of the call that produced the value, so it exists exactly when that call's change does.
    /// </summary>
    Task<SecretSlotDto> KeepForRevealAsync(SecretSlotCaller caller, SecretSlotAsk ask, string value, CancellationToken ct);

    /// <summary>
    /// The value of a reveal slot <paramref name="userId"/> owns (recorded as a SecretRevealedToPerson event), cleared as it is read (one conditional update: two reveals at once cannot both
    /// get it). <see cref="Exceptions.SecretSlotNotFoundException"/> for anyone else or a fill slot; <see cref="Exceptions.SecretRevealClosedException"/>
    /// once it was shown or expired.
    /// </summary>
    Task<RevealedSecretDto> RevealAsync(string slotId, int userId, CancellationToken ct);
}
