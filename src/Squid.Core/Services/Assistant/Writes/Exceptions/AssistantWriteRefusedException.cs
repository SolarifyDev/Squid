namespace Squid.Core.Services.Assistant.Writes.Exceptions;

/// <summary>What the assistant's write policy refuses with: one subclass per reason, so a caller can catch them all (a preview reports them) and a reply names the one.</summary>
public abstract class AssistantWriteRefusedException(string message) : InvalidOperationException(message);
