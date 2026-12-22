using System.Globalization;
using Squid.Core.Settings.Security;

namespace Squid.Core.Services.Security;

/// <summary>
/// Validates static encryption configuration (<c>WriteFormat</c>, <c>MaxBatchParallelism</c>, keyring shape,
/// and rewrap throttling parameters) eagerly at container startup so typos fail fast during boot rather than
/// surfacing on the first request that touches secrets.
/// MasterKey presence/strength remains checked on first scoped encryption use so deployments with no secrets
/// keep the documented startup contract.
/// </summary>
public sealed class VariableEncryptionStartupCheck(SecuritySetting setting) : IStartable
{
    public void Start() => ValidateConfiguration(setting);

    public static void ValidateConfiguration(SecuritySetting setting)
    {
        if (setting == null)
            throw new ArgumentNullException(nameof(setting));

        _ = VariableEncryptionService.ResolveWriteFormat(setting.WriteFormat);

        if (setting.MaxBatchParallelism is <= 0)
            throw new InvalidOperationException(
                $"Security:VariableEncryption:MaxBatchParallelism must be a positive integer when set (got {setting.MaxBatchParallelism}).");

        if (setting.RewrapBatchSize is <= 0)
            throw new InvalidOperationException(
                $"Security:VariableEncryption:RewrapBatchSize must be a positive integer when set (got {setting.RewrapBatchSize}).");

        if (setting.RewrapBatchDelayMs is < 0)
            throw new InvalidOperationException(
                $"Security:VariableEncryption:RewrapBatchDelayMs must be non-negative when set (got {setting.RewrapBatchDelayMs}).");

        if (setting.RewrapMaxVariablesPerRun is <= 0)
            throw new InvalidOperationException(
                $"Security:VariableEncryption:RewrapMaxVariablesPerRun must be a positive integer when set (got {setting.RewrapMaxVariablesPerRun}).");

        if (setting.ActiveKeyId is < 0)
            throw new InvalidOperationException(
                $"Security:VariableEncryption:ActiveKeyId must be a non-negative integer (got {setting.ActiveKeyId}).");

        var keyIds = new HashSet<int>();
        if (setting.Keys is { Count: > 0 })
        {
            foreach (var rawId in setting.Keys.Keys)
            {
                var parsed = ParseCanonicalKeyId(rawId);
                if (!keyIds.Add(parsed))
                    throw new InvalidOperationException(
                        $"Security:VariableEncryption:Keys contains duplicate key id '{parsed}'.");
            }
        }

        var activeKeyId = setting.ActiveKeyId ?? 0;
        if (keyIds.Count > 0)
        {
            if (!keyIds.Contains(activeKeyId))
                throw new InvalidOperationException(
                    $"Security:VariableEncryption:ActiveKeyId '{activeKeyId}' is not present in Security:VariableEncryption:Keys.");
        }
        else if (activeKeyId != 0)
        {
            throw new InvalidOperationException(
                $"Security:VariableEncryption:ActiveKeyId '{activeKeyId}' requires Security:VariableEncryption:Keys to be configured (single MasterKey maps to key id 0).");
        }
    }

    internal static int ParseCanonicalKeyId(string rawId)
    {
        if (string.IsNullOrEmpty(rawId)
            || !int.TryParse(rawId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 0
            || !string.Equals(parsed.ToString(CultureInfo.InvariantCulture), rawId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Security:VariableEncryption:Keys contains invalid key id '{rawId}'. Key IDs must be canonical non-negative integers (e.g. '0', '1').");
        }

        return parsed;
    }
}
