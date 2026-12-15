namespace Squid.Core.Services.Assistant.Settings.Exceptions;

/// <summary>Another change to the settings was saved at the same moment; the caller can read them again and retry.</summary>
public sealed class AssistantModelSettingsConcurrentChangeException() : InvalidOperationException("The assistant model settings were changed at the same moment. Reload them and try again")
{
    public const string ErrorKind = "AssistantModelSettingsConcurrentChange";
}
