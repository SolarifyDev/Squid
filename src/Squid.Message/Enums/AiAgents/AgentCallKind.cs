namespace Squid.Message.Enums.AiAgents;

/// <summary>How a message an AI agent submitted reached the pipeline, as the risk gate tells them apart.</summary>
public enum AgentCallKind
{
    /// <summary>A read (any message that is not a command), a plan preview included.</summary>
    Read,

    /// <summary>A request whose handler changes stored state all the same (<c>[ChangesState]</c>): allowed like a read, but a ReadOnly space refuses it like a change.</summary>
    StateChangingRead,

    /// <summary>The apply of a previewed plan: its own checks (token, drift, confirmation) decide; each operation is gated again as it runs.</summary>
    PlanApply,

    /// <summary>An operation the plan driver runs while applying a plan: its risk was confirmed by the plan.</summary>
    PlanOperation,

    /// <summary>An operation sent for a dry run while a plan is previewed or summarised: nothing runs, the plan reports its risk.</summary>
    Previewed,

    /// <summary>A command sent on its own, outside any plan.</summary>
    Direct
}
