using Squid.Message.Hardening;

namespace Squid.Core.Services.DeploymentExecution.Script;

/// <summary>
/// The ONE place that decides which sensitive-variable envelope a receiver gets. V2 whenever the receiving side is
/// KNOWN to read it, V1 otherwise — so an unknown or old agent keeps working with no config change.
/// <see cref="EnforcementMode"/> (the existing SQUID_SENSITIVE_VAR_ENCRYPTION_ENFORCEMENT) stays the operator override:
/// Strict forces V2 everywhere, Off pins V1 everywhere, Warn (default) follows what the receiver is known to accept.
/// </summary>
public static class SensitiveVariableFormatPolicy
{
    /// <summary>First agent line whose bundled Calamari and Tentacle masker both read V2 (readers landed in 1.5.9 / 1.6.0; 1.7.0 is the documented floor).</summary>
    public const string MinimumV2AgentVersion = "1.7.0";

    public static SensitiveVariableFormat Decide(EnforcementMode mode, SensitiveVariableReceiver receiver)
    {
        if (mode == EnforcementMode.Strict) return SensitiveVariableFormat.V2;
        if (mode == EnforcementMode.Off) return SensitiveVariableFormat.V1;

        return AcceptsV2(receiver) ? SensitiveVariableFormat.V2 : SensitiveVariableFormat.V1;
    }

    public static bool AcceptsV2(SensitiveVariableReceiver receiver)
    {
        if (receiver.IsServerLocal) return true;

        return TryParseCoreVersion(receiver.AgentVersion, out var version) && version >= Version.Parse(MinimumV2AgentVersion);
    }

    internal static bool TryParseCoreVersion(string raw, out Version version)
    {
        version = null;

        if (string.IsNullOrWhiteSpace(raw)) return false;

        var core = raw.Trim().TrimStart('v', 'V');
        var end = core.IndexOfAny(new[] { '-', '+' });

        if (end >= 0) core = core[..end];

        return Version.TryParse(core, out version);
    }
}

/// <summary>Who will decrypt the payload: Calamari on this server (always current), an agent of a known version, or unknown (default).</summary>
public readonly record struct SensitiveVariableReceiver(bool IsServerLocal, string AgentVersion)
{
    public static SensitiveVariableReceiver ServerLocal => new(true, null);

    public static SensitiveVariableReceiver Agent(string agentVersion) => new(false, agentVersion);
}
