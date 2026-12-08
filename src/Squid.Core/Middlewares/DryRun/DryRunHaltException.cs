namespace Squid.Core.Middlewares.DryRun;

/// <summary>
/// Stops a message marked for a dry run right before its handler. It passes through every outer step as a failure, so the unit of work saves
/// nothing; whoever sent the dry run catches it as the sign that every check passed. Reaching the exception filter is a bug.
/// </summary>
public sealed class DryRunHaltException(Type messageType) : Exception($"{messageType.Name} was sent for a dry run and stopped before its handler")
{
    public Type MessageType { get; } = messageType;
}
