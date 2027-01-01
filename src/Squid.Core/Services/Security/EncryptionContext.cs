namespace Squid.Core.Services.Security;

/// <summary>
/// Domain-separation context bound into V3 key derivation (HKDF info) and AES-GCM AAD.
/// Legacy V1/V2 envelopes ignore <see cref="Purpose"/> on decrypt for backward compatibility.
/// </summary>
public readonly record struct EncryptionContext(string Purpose, int ScopeId = 0)
{
    public string NormalizedPurpose => string.IsNullOrWhiteSpace(Purpose) ? EncryptionPurposes.Legacy : Purpose;
}

/// <summary>
/// Stable persisted purpose identifiers bound into V3 ciphertexts.
/// Once written to storage, renaming a constant breaks decryption of V3 rows written under it.
/// </summary>
public static class EncryptionPurposes
{
    public const string Legacy = "legacy";
    public const string Variable = "variable";
    public const string AccountCredentials = "account.credentials";
    public const string CertificatePassword = "certificate.password";
    public const string CertificateData = "certificate.data";
    public const string FeedPassword = "feed.password";
    public const string EndpointSecret = "endpoint.secret";
    public const string StepProperty = "step.property";
    public const string PromptedForm = "prompted.form";
    public const string CheckpointOutput = "checkpoint.output";
    public const string SecretSlot = "secret.slot";
    public const string PackageStore = "package.store";
    public const string DataStreamKey = "datastream.key";
    public const string QueueMessageKey = "queue.message.key";
    public const string AppSetupVariables = "app.setup.variables";
    public const string AppSourceToken = "app.source.token";
    public const string OctopusExportPassword = "octopus.export.password";
    public const string OctopusSessionFileKey = "octopus.session.file.key";
    public const string ServerSecret = "server.secret";
    public const string AssistantModel = "assistant.model";
    public const string TwoFactorSecret = "auth.mfa";
}
