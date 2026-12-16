using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>Whether the assistant can be used now, by the built-in engine, a person's own computer, or either. Reads the settings' status only, so asking costs no decryption and exposes nothing of the connection.</summary>
public interface IAssistantAvailabilityService : IScopedDependency
{
    Task<AssistantAvailabilityDto> GetAsync(CancellationToken ct);
}

/// <inheritdoc cref="IAssistantAvailabilityService"/>
public sealed class AssistantAvailabilityService(IAssistantModelStatusReader status) : IAssistantAvailabilityService
{
    public async Task<AssistantAvailabilityDto> GetAsync(CancellationToken ct)
    {
        var current = await status.GetAsync(ct).ConfigureAwait(false);

        return new AssistantAvailabilityDto { Available = current.Available || current.Limits.AllowLocalEngines, Builtin = current.Available, LocalEngines = current.Limits.AllowLocalEngines };
    }
}
