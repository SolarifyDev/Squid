namespace Squid.Core.Settings.Security;

public class SecuritySetting(IConfiguration configuration) : IConfigurationSetting
{
    private const string MasterKeyPath = "Security:VariableEncryption:MasterKey";
    private const string PreviousMasterKeysPath = "Security:VariableEncryption:PreviousMasterKeys";
    private const string EnableV3WritesPath = "Security:VariableEncryption:EnableV3Writes";
    private string _masterKeyOverride;
    private bool _hasMasterKeyOverride;

    // Settings are registered as singletons. Read IConfiguration on access so a reload is visible
    // to the next scoped encryption service, while a service keeps its own immutable key snapshot.
    public string MasterKey
    {
        get => _hasMasterKeyOverride ? _masterKeyOverride : configuration[MasterKeyPath];
        set
        {
            _masterKeyOverride = value;
            _hasMasterKeyOverride = true;
        }
    }

    /// <summary>Retired keys are read-only fallbacks for V1/V2 values and key-id-selected V3 Variables.</summary>
    public IReadOnlyList<string> PreviousMasterKeys => configuration.GetSection(PreviousMasterKeysPath)
        .GetChildren()
        .Select(child => child.Value)
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .ToArray();

    /// <summary>V3 writes are opt-in so every server can read V3 before any server emits it.</summary>
    public bool EnableV3Writes => bool.TryParse(configuration[EnableV3WritesPath], out var enabled) && enabled;
}
