using System.Security.Cryptography;
using System.Text;

namespace Squid.Core.Settings.Authentication;

/// <summary>
/// A 256-bit key derived from the JWT signing key with HKDF-SHA256 under a purpose string (<c>info</c>). The JWT key is always configured and
/// shared by every replica; each purpose gets its own key, so a value made for one purpose never verifies for another, nor as a JWT.
/// </summary>
public static class JwtDerivedKey
{
    private const int JwtKeyMinimumBytes = 256 / 8;

    // The JWT key is padded the way UserTokenService pads it before signing.
    public static byte[] Derive(string jwtKey, string info)
    {
        if (string.IsNullOrEmpty(jwtKey))
            throw new InvalidOperationException("Authentication:Jwt:SymmetricKey is not configured");

        var ikm = Encoding.UTF8.GetBytes(jwtKey.PadRight(JwtKeyMinimumBytes, '\0'));

        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt: null, info: Encoding.UTF8.GetBytes(info));
    }
}
