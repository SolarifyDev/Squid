namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>The person cancelled the run; the worker ends it as Cancelled.</summary>
public sealed class AssistantRunCancelledException() : InvalidOperationException("The run was cancelled");
