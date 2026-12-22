namespace Squid.Core.Services.Assistant.Writes.Exceptions;

/// <summary>The operation touches a protected environment, where the in-product assistant never applies a change: nothing ran, and no approval was asked for.</summary>
public sealed class AssistantProtectedEnvironmentException(string operationId, string environmentName) : AssistantWriteRefusedException($"The assistant cannot apply {operationId}: it touches the protected environment {environmentName}. Tell the user to do this one themselves in Squid")
{
    public const string ErrorKind = "AssistantProtectedEnvironment";

    public string OperationId { get; } = operationId;

    public string EnvironmentName { get; } = environmentName;
}
