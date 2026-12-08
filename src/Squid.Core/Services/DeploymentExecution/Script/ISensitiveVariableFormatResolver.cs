using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Message.Hardening;

namespace Squid.Core.Services.DeploymentExecution.Script;

public interface ISensitiveVariableFormatResolver : IScopedDependency
{
    /// <summary>Format for an agent machine, from the version its capabilities probe reported; cold cache or unparseable version → V1.</summary>
    SensitiveVariableFormat ForMachine(int machineId);

    /// <summary>Format for Calamari executed on this server (same build as the encryptor).</summary>
    SensitiveVariableFormat ForServerLocal();
}

public sealed class SensitiveVariableFormatResolver : ISensitiveVariableFormatResolver
{
    private readonly IMachineRuntimeCapabilitiesCache _capabilitiesCache;
    private readonly Func<EnforcementMode> _readMode;

    public SensitiveVariableFormatResolver(IMachineRuntimeCapabilitiesCache capabilitiesCache = null) : this(capabilitiesCache, ReadEnvMode)
    {
    }

    internal SensitiveVariableFormatResolver(IMachineRuntimeCapabilitiesCache capabilitiesCache, Func<EnforcementMode> readMode)
    {
        _capabilitiesCache = capabilitiesCache;
        _readMode = readMode;
    }

    public SensitiveVariableFormat ForMachine(int machineId)
    {
        var agentVersion = _capabilitiesCache?.TryGet(machineId)?.AgentVersion;
        var receiver = SensitiveVariableReceiver.Agent(agentVersion);
        var mode = _readMode();
        var format = SensitiveVariableFormatPolicy.Decide(mode, receiver);

        if (format == SensitiveVariableFormat.V1 && mode == EnforcementMode.Warn)
            WarnLegacy(machineId, agentVersion);

        return format;
    }

    public SensitiveVariableFormat ForServerLocal() => SensitiveVariableFormatPolicy.Decide(_readMode(), SensitiveVariableReceiver.ServerLocal);

    private static EnforcementMode ReadEnvMode() => EnforcementModeReader.Read(SquidVariableEncryption.EncryptionEnforcementEnvVar);

    private static void WarnLegacy(int machineId, string agentVersion)
    {
        Log.Warning("Machine {MachineId} (agent version {AgentVersion}) is not known to read V2 sensitive-variable envelopes; sending legacy V1 (AES-128-CBC). Upgrade the agent to {MinimumVersion} or later to get V2 automatically", machineId, string.IsNullOrEmpty(agentVersion) ? "unknown" : agentVersion, SensitiveVariableFormatPolicy.MinimumV2AgentVersion);
    }
}
