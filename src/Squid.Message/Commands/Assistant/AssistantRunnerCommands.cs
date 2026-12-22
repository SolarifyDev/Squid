using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Assistant.Runners;
using Squid.Message.Response;

namespace Squid.Message.Commands.Assistant;

/// <summary>Makes a one-time code, valid for ten minutes, that pairs the signed-in person's computer with Squid. An earlier code of theirs stops working.</summary>
[MessageSummary("Make a one-time code that pairs your computer with the assistant.")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
[InteractiveSessionOnly]
public class CreateAssistantRunnerPairingCommand : ICommand
{
}

public class CreateAssistantRunnerPairingResponse : SquidResponse<AssistantRunnerPairingDto>
{
}

/// <summary>Removes one of the caller's paired computers at once: its credentials stop working and its runs in progress end as failed.</summary>
[MessageSummary("Remove a paired computer.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
[InteractiveSessionOnly]
public class DeleteAssistantRunnerCommand : ICommand
{
    public Guid RunnerId { get; set; }
}

public class DeleteAssistantRunnerResponse : SquidResponse
{
}
