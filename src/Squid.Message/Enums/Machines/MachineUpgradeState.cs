namespace Squid.Message.Enums.Machines;

/// <summary>Where a machine's agent upgrade stands.</summary>
public enum MachineUpgradeState
{
    /// <summary>The agent has reported no upgrade (none that is later than the one the caller named), and Squid is not sending one.</summary>
    NotReported = 0,

    /// <summary>Squid sends the upgrade to the agent, which has said nothing of it yet.</summary>
    Starting = 1,

    Running = 2,

    /// <summary>It ended, well or not: the status says how.</summary>
    Finished = 3
}
