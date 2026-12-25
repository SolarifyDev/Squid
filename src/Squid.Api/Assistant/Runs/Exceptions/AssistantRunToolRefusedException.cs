using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs.Exceptions;

/// <summary>The model asked for a tool the assistant may not run (or the user it acts for may not be acted as): the run ends rather than going on with an answer built on a refused call.</summary>
public sealed class AssistantRunToolRefusedException(string tool) : AssistantRunFailureException(AssistantRunErrorKind.ToolRefused, $"The assistant asked for a tool it is not allowed to use ({tool}), so it stopped.")
{
    public string Tool { get; } = tool;
}
