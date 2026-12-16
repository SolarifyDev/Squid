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
        Options = settings.ToOptions(),
        TestedSuccessfully = IsTested(settings),
        LastTestedDate = settings.TestedDate
    };

    private static bool IsTested(AssistantModelSettings settings)
    {
        if (string.IsNullOrEmpty(settings.TestedFingerprint)) return false;

        var connection = new ModelConnection(settings.Endpoint, settings.ApiKey, settings.Model, null).WithOptions(settings.ToOptions());

        return settings.TestedFingerprint == AssistantModelFingerprint.Compute(settings.Format, connection);
    }

    private static AssistantModelSettings BuildSettings(UpdateAssistantModelSettingsCommand command, string format, string endpoint, string apiKey) => new()
    {
        Enabled = command.Enabled,
        Format = format,
        Endpoint = endpoint,
        Model = command.Model.Trim(),
        ApiKey = apiKey,
        Options = AssistantModelOptionsJson.Serialize(command.Options)
    };
}

public static class AssistantModelSettingsMapping
{
    public static AssistantModelOptions ToOptions(this AssistantModelSettings settings) => AssistantModelOptionsJson.Parse(settings.Options);

    /// <summary>The connection with what the options send to the model: the extra request fields and the output limit.</summary>
    public static ModelConnection WithOptions(this ModelConnection connection, AssistantModelOptions options)
    {
        var limits = AssistantModelOptionCatalog.Resolve(options);

        return connection with { ExtraRequestFields = limits.ExtraRequestFields, MaxOutputTokens = limits.MaxOutputTokens };
    }
}
