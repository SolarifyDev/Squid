using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

public sealed partial class AssistantModelSettingsService
{
    private static void EnsureValid(IModelClient client, string endpoint, string apiKey, string model, AssistantModelLimits limits)
    {
        var problems = AssistantModelSettingsRules.Validate(client.Describe(), endpoint, apiKey, model?.Trim(), limits);

        if (problems.Count > 0) throw new AssistantModelSettingsInvalidException(problems);
    }

    private static void EnsureTestedWhenEnabled(bool enabled, string format, ModelConnection connection, AssistantModelSettings stored)
    {
        if (!enabled) return;

        if (stored?.TestedFingerprint != AssistantModelFingerprint.Compute(format, connection)) throw new AssistantModelNotTestedException();
    }

    private static ModelConnection BuildConnection(string endpoint, string apiKey, string model, AssistantModelLimits limits)
    {
        var seconds = Math.Min((limits ?? new AssistantModelLimits()).MaxRunDurationSeconds, MaxTestSeconds);

        return new ModelConnection(endpoint, apiKey, model?.Trim(), TimeSpan.FromSeconds(seconds));
    }
}
