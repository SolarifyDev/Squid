namespace Squid.Core.Services.Assistant.Settings;

/// <summary>
/// Reads the Squid context the way the assistant does, as the person pressing Test: the <c>squid_get_context</c> tool, run as that person in a space they are a member of, through the same executor a
/// conversation uses. Implemented by the host that has the tools. Not a dependency the container registers by scanning, so a host without the tools says so by not registering one.
/// </summary>
public interface IAssistantContextProbe
{
    /// <summary>Never throws for a failure of the read: the failure is the result.</summary>
    Task<ContextProbeResult> ReadAsync(CancellationToken ct);
}

/// <summary>What the context read answered: its text when it worked; otherwise <see cref="Reason"/>, a sentence safe to show.</summary>
public sealed record ContextProbeResult(bool Succeeded, string Text, string Reason);
