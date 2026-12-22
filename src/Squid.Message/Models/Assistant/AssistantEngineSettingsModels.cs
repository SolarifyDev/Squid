namespace Squid.Message.Models.Assistant;

/// <summary>The administrator's switch for engines other than the server's own model.</summary>
public class AssistantEngineSettingsDto : IBaseModel
{
    /// <summary>Whether people may run the assistant on their own computer. Off: nobody can pair a computer or start a conversation on one, and no work is handed to the computers already paired. On when nothing was saved.</summary>
    public bool AllowLocalEngines { get; set; } = true;
}
