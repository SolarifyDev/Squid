namespace Squid.Core.Services.Assistant.Settings;

/// <summary>
/// The part of the assistant_model_settings row that needs no decryption: whether the assistant is on, its resolved limits, and whether a passing test is recorded.
/// A sibling of <see cref="IAssistantModelDataProvider"/> for callers that poll (the run worker) or answer every signed-in user (availability), which must not pay for opening the key's envelope.
/// </summary>
public interface IAssistantModelStatusReader : IScopedDependency
{
    /// <summary>The status, or the default (off, nothing tested) when nothing was ever saved or tested.</summary>
    Task<AssistantModelStatus> GetAsync(CancellationToken ct);
}

/// <summary>What <see cref="IAssistantModelStatusReader"/> reads; <see cref="AllowLocalEngines"/> is the administrator's switch for people's own computers (on when nothing was saved); <see cref="Tested"/> is that a fingerprint of a passing test is stored (enabling the assistant requires one, so an enabled assistant is a tested one).</summary>
public sealed record AssistantModelStatus(bool Enabled, AssistantRunLimits Limits, bool Tested, bool AllowLocalEngines = true)
{
    public static AssistantModelStatus Off { get; } = new(false, AssistantModelOptionCatalog.Resolve(null), false);

    public int MaxConcurrent => Limits.MaxConcurrentRuns;

    /// <summary>The assistant is on and its connection was tested.</summary>
    public bool Available => Enabled && Tested;
}
