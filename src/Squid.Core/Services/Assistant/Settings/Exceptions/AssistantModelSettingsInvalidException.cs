namespace Squid.Core.Services.Assistant.Settings.Exceptions;

/// <summary>The settings do not satisfy what the format and the limits allow.</summary>
public sealed class AssistantModelSettingsInvalidException(IReadOnlyList<string> problems) : InvalidOperationException($"The assistant model settings are invalid: {string.Join("; ", problems)}")
{
    public const string ErrorKind = "AssistantModelSettingsInvalid";

    public IReadOnlyList<string> Problems { get; } = problems;
}
