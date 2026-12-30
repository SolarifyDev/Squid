using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Security;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaSecretProtector(
    Lazy<IMasterKeyProvider> masterKeyProvider,
    Lazy<IVariableEncryptionService> encryption) : IMfaSecretProtector
{
    private readonly Lazy<IMasterKeyProvider> _masterKeyProvider = masterKeyProvider ?? throw new ArgumentNullException(nameof(masterKeyProvider));
    private readonly Lazy<IVariableEncryptionService> _encryption = encryption ?? throw new ArgumentNullException(nameof(encryption));

    public bool IsMasterKeyReady()
    {
        try
        {
            return _masterKeyProvider.Value.GetActiveKey().IsStrongKey;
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
        var ciphertext = service.EncryptV3(rawSecret, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, userId));

        if (string.IsNullOrWhiteSpace(ciphertext) || !ciphertext.StartsWith(VariableEncryptionService.EncryptionPrefixV3, StringComparison.Ordinal))
            throw new MfaMasterKeyRequiredException();

        return ciphertext;
    }

    public string Unprotect(string ciphertext, int userId)
    {
        EnsureMasterKeyReady();

        var service = _encryption.Value;

        if (string.IsNullOrWhiteSpace(ciphertext) || !VariableEncryptionService.IsModernEnvelope(ciphertext))
            throw new InvalidOperationException("Stored two-factor secret is not in a valid V2/V3 encrypted envelope.");

        var plaintext = service.Decrypt(ciphertext, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, userId));

        if (string.IsNullOrWhiteSpace(plaintext))
            throw new InvalidOperationException("Decrypted two-factor secret is empty.");

        return plaintext;
    }
}
