namespace Squid.Core.Settings.Security;

public class SecuritySetting(IConfiguration configuration) : IConfigurationSetting
{
    public string MasterKey { get; set; } = configuration.GetValue<string>("Security:VariableEncryption:MasterKey");

    /// <summary>
    /// Optional cap on concurrent batch variable encrypt/decrypt operations.
    /// When unset or non-positive, defaults to <see cref="System.Environment.ProcessorCount"/>.
    /// </summary>
    public int? MaxBatchParallelism { get; set; } = configuration.GetValue<int?>("Security:VariableEncryption:MaxBatchParallelism");
}