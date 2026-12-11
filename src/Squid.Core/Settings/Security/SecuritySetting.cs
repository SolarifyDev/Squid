namespace Squid.Core.Settings.Security;

public class SecuritySetting(IConfiguration configuration) : IConfigurationSetting
{
    public string MasterKey { get; set; } = configuration.GetValue<string>("Security:VariableEncryption:MasterKey");

    /// <summary>
    /// Optional key ring mapping integer key IDs to base64-encoded master keys
    /// (<c>Security:VariableEncryption:Keys:{id}</c>). When unset, <see cref="MasterKey"/> maps to key ID <c>0</c>.
    /// </summary>
    public Dictionary<string, string> Keys { get; set; } = ReadKeys(configuration);

    /// <summary>Active key ID used for new encryptions. Defaults to <c>0</c>.</summary>
    public int? ActiveKeyId { get; set; } = configuration.GetValue<int?>("Security:VariableEncryption:ActiveKeyId");

    /// <summary>
    /// Optional cap on concurrent batch variable encrypt/decrypt operations.
    /// When unset, defaults to <c>Math.Min(Environment.ProcessorCount, 4)</c>. Must be positive when specified.
    /// </summary>
    public int? MaxBatchParallelism { get; set; } = configuration.GetValue<int?>("Security:VariableEncryption:MaxBatchParallelism");

    /// <summary>
    /// Envelope format emitted for new encryptions: <c>"V2"</c> (default for expand/contract rolling upgrade)
    /// or <c>"V3"</c> (per-payload random salt + HKDF-SHA256 + keyId + purpose-bound AAD).
    /// Decrypts always accept V1, V2, and V3 regardless of this setting.
    /// </summary>
    public string WriteFormat { get; set; } = configuration.GetValue<string>("Security:VariableEncryption:WriteFormat");

    /// <summary>Maximum number of batches processed per background rewrap run. Defaults to 50.</summary>
    public int? RewrapBatchSize { get; set; } = configuration.GetValue<int?>("Security:VariableEncryption:RewrapBatchSize");

    /// <summary>Minimum delay in milliseconds between rewrap batches. Defaults to 100.</summary>
    public int? RewrapBatchDelayMs { get; set; } = configuration.GetValue<int?>("Security:VariableEncryption:RewrapBatchDelayMs");

    /// <summary>Maximum number of sensitive variable rows rewrapped per background run. Defaults to 200.</summary>
    public int? RewrapMaxVariablesPerRun { get; set; } = configuration.GetValue<int?>("Security:VariableEncryption:RewrapMaxVariablesPerRun");

    private static Dictionary<string, string> ReadKeys(IConfiguration configuration)
    {
        var section = configuration.GetSection("Security:VariableEncryption:Keys");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var child in section.GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value))
                result[child.Key] = child.Value;
        }

        return result;
    }
}