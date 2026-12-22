using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaSecretProtector(
    SecuritySetting securitySetting,
    Lazy<IVariableEncryptionService> encryption) : IMfaSecretProtector
{
    private readonly SecuritySetting _securitySetting = securitySetting ?? throw new ArgumentNullException(nameof(securitySetting));
    private readonly Lazy<IVariableEncryptionService> _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));

    public bool IsMasterKeyReady()
    {
        try
        {
            return new ConfigurationMasterKeyProvider(_securitySetting).GetActiveKey().IsStrongKey;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void EnsureMasterKeyReady()
    {
        if (!IsMasterKeyReady())
            throw new MfaMasterKeyRequiredException();
    }

    public string Protect(string rawSecret, int userId)
    {
        if (string.IsNullOrWhiteSpace(rawSecret))
            throw new ArgumentException("Two-factor secret cannot be empty.", nameof(rawSecret));

        EnsureMasterKeyReady();

        var service = _encryption.Value;
        var ciphertext = service.Encrypt(rawSecret, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, userId));

        if (string.IsNullOrWhiteSpace(ciphertext) || !service.IsValidEncryptedValue(ciphertext))
            throw new MfaMasterKeyRequiredException();

        return ciphertext;
    }

    public string Unprotect(string ciphertext, int userId)
    {
        EnsureMasterKeyReady();

        var service = _encryption.Value;

        if (string.IsNullOrWhiteSpace(ciphertext) || !service.IsValidEncryptedValue(ciphertext))
            throw new InvalidOperationException("Stored two-factor secret is not in a valid encrypted envelope.");

        var plaintext = service.Decrypt(ciphertext, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, userId));

        if (string.IsNullOrWhiteSpace(plaintext))
            throw new InvalidOperationException("Decrypted two-factor secret is empty.");

        return plaintext;
    }
}
