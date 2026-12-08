namespace Squid.Message.Attributes;

/// <summary>
/// Marks a request (a read by its shape) whose handler changes stored state all the same (an Octopus import preview records it on the
/// session). The AI-agent gate counts it as a change for a space whose agent policy only lets agents read; nothing else treats it differently.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ChangesStateAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}
