using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Message.Commands.Assistant;

/// <summary>Saves whether people may run the assistant on their own computer. It needs no model connection and does not touch it.</summary>
[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Save whether people may run the assistant on their own computer.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class UpdateAssistantEngineSettingsCommand : ICommand
{
    public bool AllowLocalEngines { get; set; }
}

public class UpdateAssistantEngineSettingsResponse : SquidResponse<AssistantEngineSettingsDto>
{
}
