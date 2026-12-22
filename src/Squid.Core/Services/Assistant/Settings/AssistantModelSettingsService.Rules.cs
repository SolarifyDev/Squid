using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

public sealed partial class AssistantModelSettingsService
{
    private static void EnsureValid(IModelClient client, string endpoint, string apiKey, string model, AssistantModelOptions options)
    {
        var problems = AssistantModelSettingsRules.Validate(client.Describe(), endpoint, apiKey, model?.Trim(), options);

        if (problems.Count > 0) throw new AssistantModelSettingsInvalidException(problems);
    }

    private static void EnsureTestedWhenEnabled(bool enabled, string format, ModelConnection connection, AssistantModelSettings stored)
    {
        if (!enabled) return;

        if (stored?.TestedFingerprint != AssistantModelFingerprint.Compute(format, connection)) throw new AssistantModelNotTestedException();
    }

    // A test never waits longer than MaxTestSeconds; a run has no request timeout.
    private static ModelConnection BuildConnection(string endpoint, string apiKey, string model, AssistantModelOptions options) => new ModelConnection(endpoint, apiKey, model?.Trim(), TimeSpan.FromSeconds(MaxTestSeconds)).WithOptions(options);
}
