namespace Squid.Message.Enums.Secrets;

/// <summary>Where a secret slot is. Stored as <c>smallint</c> in <c>secret_slot.state</c>; the values are persisted, never renumber.</summary>
public enum SecretSlotState : short
{
    /// <summary>Asked for; nobody has entered the value yet.</summary>
    Pending = 1,

    /// <summary>The person entered the value; a plan of the agent that asked may use it once.</summary>
    Filled = 2,

    /// <summary>A plan used the value; the slot can be used by nothing else.</summary>
    Consumed = 3
}
