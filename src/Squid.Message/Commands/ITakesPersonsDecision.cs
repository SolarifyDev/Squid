namespace Squid.Message.Commands;

/// <summary>
/// A command that can carry a decision only a person may take. It is a High risk command, so a plan with it needs a confirmation; once it carries a decision, only the approval of a person counts, not what the caller says one
/// confirmed. The person reads each decision before they approve. Implemented explicitly, so that it is no field of the request.
/// </summary>
public interface ITakesPersonsDecision
{
    /// <summary>One sentence for each decision; empty when the command carries none.</summary>
    IReadOnlyList<string> PersonsDecisions { get; }
}
