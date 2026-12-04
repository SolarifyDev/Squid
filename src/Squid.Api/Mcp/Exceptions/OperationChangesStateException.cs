namespace Squid.Api.Mcp.Exceptions;

/// <summary>A tool that only reads was asked to send an operation that changes state (a command, or a request marked <c>[ChangesState]</c>); nothing was sent.</summary>
public sealed class OperationChangesStateException : InvalidOperationException
{
    public const string ErrorKind = "OperationChangesState";

    public OperationChangesStateException(string tool, string operationId) : base($"{operationId} changes state, and {tool} only sends reads")
    {
        Tool = tool;
        OperationId = operationId;
    }

    public string Tool { get; }

    public string OperationId { get; }
}
