using Squid.Core.Persistence.Entities.Assistant;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

public sealed partial class AssistantModelSettingsService
{
    private static AssistantModelSettingsDto ToDto(AssistantModelSettings settings) => new()
    {
        Enabled = settings.Enabled,
        Format = settings.Format,
        Endpoint = settings.Endpoint,
        ApiKeyConfigured = !string.IsNullOrEmpty(settings.ApiKey),
        Model = settings.Model,
        Limits = settings.ToLimits(),
        TestedSuccessfully = IsTested(settings),
        LastTestedDate = settings.TestedDate
    };

    private static bool IsTested(AssistantModelSettings settings)
    {
        if (string.IsNullOrEmpty(settings.TestedFingerprint)) return false;

        var connection = new ModelConnection(settings.Endpoint, settings.ApiKey, settings.Model, TimeSpan.Zero);

        return settings.TestedFingerprint == AssistantModelFingerprint.Compute(settings.Format, connection);
    }

    private static AssistantModelSettings BuildSettings(UpdateAssistantModelSettingsCommand command, string format, string endpoint, string apiKey) => new()
    {
        Enabled = command.Enabled,
        Format = format,
        Endpoint = endpoint,
        Model = command.Model.Trim(),
        ApiKey = apiKey,
        MaxConcurrentConversations = command.Limits.MaxConcurrentConversations,
        MaxTurnsPerRun = command.Limits.MaxTurnsPerRun,
        MaxOutputTokensPerTurn = command.Limits.MaxOutputTokensPerTurn,
        MaxRunDurationSeconds = command.Limits.MaxRunDurationSeconds
    };
}

public static class AssistantModelSettingsMapping
{
    public static AssistantModelLimits ToLimits(this AssistantModelSettings settings) => new()
    {
        MaxConcurrentConversations = settings.MaxConcurrentConversations,
        MaxTurnsPerRun = settings.MaxTurnsPerRun,
        MaxOutputTokensPerTurn = settings.MaxOutputTokensPerTurn,
        MaxRunDurationSeconds = settings.MaxRunDurationSeconds
    };
}
