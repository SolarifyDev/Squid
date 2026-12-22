namespace Squid.Message.Enums.Secrets;

/// <summary>Which way a secret slot's value goes. Stored as <c>smallint</c> in <c>secret_slot.kind</c>; the values are persisted, never renumber.</summary>
public enum SecretSlotKind : short
{
    /// <summary>A person enters the value for a plan of their AI agent, which uses it once.</summary>
    Fill = 1,

    /// <summary>The server kept a value for a person (one an AI agent's call produced, such as a new API key) for them to view once.</summary>
    Reveal = 2
}
