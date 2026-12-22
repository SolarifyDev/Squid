namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>The conversation of a run taken over already ends with the model's answer: the run is finished Completed, without asking the model again.</summary>
public sealed class AssistantRunAlreadyAnsweredException() : InvalidOperationException("The run's answer was already saved");
