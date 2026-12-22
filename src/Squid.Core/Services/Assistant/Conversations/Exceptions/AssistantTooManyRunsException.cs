namespace Squid.Core.Services.Assistant.Conversations.Exceptions;

/// <summary>The person already has the most runs the assistant allows at once, across their conversations: wait for one to finish or cancel one. Mapped to 429.</summary>
public sealed class AssistantTooManyRunsException(int limit) : InvalidOperationException($"You already have {limit} assistant answers in progress. Wait for one to finish or cancel one, then send again")
{
    public const string ErrorKind = "AssistantTooManyRuns";

    public int Limit { get; } = limit;
}
