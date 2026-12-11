namespace Squid.Core.Settings.PublishedSecrets;

/// <summary>
/// A setting whose repository default is a secret anyone can read. <see cref="PublishedValues"/> only ever grows: rotating the committed
/// default must add the old value, never replace it, or an install still carrying it stops being recognised.
/// </summary>
public sealed record PublishedSecret(string SettingPath, IReadOnlySet<string> PublishedValues, int GeneratedBytes)
{
    /// <summary>True when the configured value is missing or is one of the published defaults, so the install has no secret of its own.</summary>
    public bool NeedsReplacement(string configuredValue) => string.IsNullOrWhiteSpace(configuredValue) || PublishedValues.Contains(configuredValue);

    /// <summary>A new random value of this secret's size: the one generator behind both the database-held replacement and a data-directory install's own key.</summary>
    public string Generate() => Squid.Core.Setup.Secrets.RandomSecret.Base64(GeneratedBytes);
}

/// <summary>
/// The registry of committed secret defaults that the runtime would otherwise accept silently. The Halibut server certificate has the same
/// problem but a different shape (a thumbprint, validated by <c>SelfCertValidator</c>); the master key is committed empty and validated by
/// the encryption service; the database password in appsettings.json is a local-development connection string.
/// </summary>
public static class KnownPublishedSecrets
{
    public const string JwtSymmetricKeyPath = "Authentication:Jwt:SymmetricKey";

    public const string PublishedJwtSymmetricKey = "change-this-squid-dev-key-to-a-long-random-secret";

    private const int JwtSymmetricKeyBytes = 64;

    public static readonly PublishedSecret Jwt = new(JwtSymmetricKeyPath, new HashSet<string>(StringComparer.Ordinal) { PublishedJwtSymmetricKey }, JwtSymmetricKeyBytes);

    public static readonly IReadOnlyList<PublishedSecret> All = new[] { Jwt };
}
