using Squid.Core.Persistence.Entities.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>The only reader and writer of the assistant_model_settings row. The key and the tested fingerprint are protected at rest here; the entity returned is never tracked and carries them decrypted.</summary>
public interface IAssistantModelDataProvider : IScopedDependency
{
    /// <summary>The row, or null when nothing was ever saved or tested.</summary>
    Task<AssistantModelSettings> GetAsync(CancellationToken ct);

    /// <summary>Writes the settings (creating the row when needed) and leaves the tested fingerprint as it is. Throws <c>AssistantModelSettingsConcurrentChangeException</c> when another first write won.</summary>
    Task SaveAsync(AssistantModelSettings settings, CancellationToken ct);

    /// <summary>Remembers the fingerprint of a fully passing test (creating the row when needed).</summary>
    Task RecordTestPassedAsync(string fingerprint, CancellationToken ct);
}
