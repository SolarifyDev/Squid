namespace Squid.Core.Services.Assistant.Writes.Exceptions;

/// <summary>The in-product assistant may not apply a plan holding this operation (it may preview and explain it): nothing ran, and no approval was asked for.</summary>
public sealed class AssistantOperationNotAllowedException(string operationId) : AssistantWriteRefusedException($"The assistant cannot apply {operationId}: it may only apply the operations it was given (deploying an existing release). It can still preview it; tell the user to do this one themselves in Squid")
{
    public const string ErrorKind = "AssistantOperationNotAllowed";

    public string OperationId { get; } = operationId;
}
