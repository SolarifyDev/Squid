namespace Squid.Core.Settings.Security;

public class SecuritySetting(IConfiguration configuration) : IConfigurationSetting
{
    public string MasterKey { get; set; } = configuration.GetValue<string>("Security:VariableEncryption:MasterKey");

    /// <summary>
    /// Optional cap on concurrent batch variable encrypt/decrypt operations.
    /// When unset or non-positive, defaults to <see cref="System.Environment.ProcessorCount"/>.
    /// </summary>
    public int? MaxBatchParallelism { get; set; } = configuration.GetValue<int?>("Security:VariableEncryption:MaxBatchParallelism");

    /// <summary>
    /// Envelope format emitted for new encryptions: <c>"V3"</c> (default — per-payload random salt + HKDF-SHA256)
    /// or <c>"V2"</c> (legacy PBKDF2-SHA256, for stage 1 of a multi-replica rolling upgrade).
    /// Decrypts always accept V1, V2, and V3 regardless of this setting.
    /// </summary>
    public string WriteFormat { get; set; } = configuration.GetValue<string>("Security:VariableEncryption:WriteFormat");
}