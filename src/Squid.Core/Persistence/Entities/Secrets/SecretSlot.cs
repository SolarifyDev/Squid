using Squid.Message.Enums.Secrets;

namespace Squid.Core.Persistence.Entities.Secrets;

/// <summary>
/// A secret a person enters for a plan of their own AI agent (or of themselves), or one the server generated for a plan: who asked, in
/// which space, the one field it fills, and the value, encrypted. A <see cref="SecretSlotKind.Reveal"/> slot goes the other way: a value an
/// AI agent's call produced, kept for the person to view once.
/// </summary>
public class SecretSlot : IEntity<string>
{
    public string Id { get; set; }

    public int SpaceId { get; set; }

    public int UserId { get; set; }

    public int ApiKeyId { get; set; }

    public SecretSlotKind Kind { get; set; } = SecretSlotKind.Fill;

    public string Label { get; set; }

    public string Purpose { get; set; }

    public SecretSlotState State { get; set; }

    public string EncryptedValue { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? FilledDate { get; set; }

    public DateTimeOffset? ConsumedDate { get; set; }

    public string ConsumedByPlanId { get; set; }

    public string TargetMessage { get; set; }

    public string TargetField { get; set; }

    public string TargetRouteValues { get; set; }

    public string TargetBodyDigest { get; set; }

    public string TargetDescription { get; set; }
}
