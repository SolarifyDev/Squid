using Squid.Message.Enums.Secrets;

namespace Squid.Message.Models.Secrets;

/// <summary>A secret slot as its owner sees it: what it is for and where it is. Never its value (a reveal slot's value only through its one-time reveal).</summary>
public class SecretSlotDto
{
    public string Id { get; set; }

    public int SpaceId { get; set; }

    /// <summary><see cref="SecretSlotKind.Fill"/>: the person enters the value. <see cref="SecretSlotKind.Reveal"/>: the person views a value the server kept for them, once.</summary>
    public SecretSlotKind Kind { get; set; } = SecretSlotKind.Fill;

    public string Label { get; set; }

    public string Purpose { get; set; }

    /// <summary>Where the value will go, in the server's own words (never the agent's), for the page to show.</summary>
    public string Target { get; set; }

    public SecretSlotState State { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? FilledDate { get; set; }
}
