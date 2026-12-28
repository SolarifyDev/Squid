namespace Squid.Message.Commands;

/// <summary>
/// A command that can carry a decision only a person may take. As soon as it does, a plan with it is applied only after a person approved it, whatever its risk and whatever the caller confirms by itself, and the person reads
/// each decision before they approve. Implemented explicitly, so that it is no field of the request.
/// </summary>
public interface ITakesPersonsDecision
{
    /// <summary>One sentence for each decision; empty when the command carries none.</summary>
    IReadOnlyList<string> PersonsDecisions { get; }
}
