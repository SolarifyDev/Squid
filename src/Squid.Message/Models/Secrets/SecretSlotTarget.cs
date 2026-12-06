namespace Squid.Message.Models.Secrets;

/// <summary>
/// The one field of the one operation a secret slot may fill, fixed when the slot is asked for: the message the operation binds as, the field's
/// JSON pointer in that message, the route values the operation names (canonical JSON) and a digest of its whole body with the secret markers
/// blanked, so the value is never sent anywhere else (another field, resource, server or host). <see cref="Description"/> is the server's own
/// wording of it, with where the value goes, which the page shows the person.
/// </summary>
public sealed record SecretSlotTarget(string Message, string Field, string RouteValues, string BodyDigest, string Description);

/// <summary>A slot asked for: in which space, under what label and purpose (the agent's words), for which <see cref="SecretSlotTarget"/>.</summary>
public sealed record SecretSlotAsk(int SpaceId, string Label, string Purpose, SecretSlotTarget Target);

/// <summary>A use of a slot by a plan: the slot, who uses it, in which space, for which target, and the plan it is used by.</summary>
public sealed record SecretSlotUse(string SlotId, SecretSlotCaller Caller, int SpaceId, SecretSlotTarget Target, string PlanId);
