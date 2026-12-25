using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Squid.Core.Settings.Authentication;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication.TwoFactor;

/// <summary>
/// RFC 6238 TOTP factor provider with fixed interoperability parameters:
/// 6 digits, 30-second period, HMAC-SHA1, +/-1 step skew, 160-bit Base32 secret.
/// </summary>
public sealed class TotpFactorProvider : ITwoFactorFactorProvider
{
    public const int Digits = 6;
    public const int PeriodSeconds = 30;
    public const int SecretByteLength = 20;
    public const int MaxStepSkew = 1;

    private const int CodeModulo = 1_000_000;

    public string FactorType => MfaFactorTypes.Totp;

    public TwoFactorEnrollmentMaterial CreateEnrollment(string issuer, string accountName)
    {
        var secretBytes = RandomNumberGenerator.GetBytes(SecretByteLength);
        try
        {
            var rawSecret = Base32Encode(secretBytes);
            return BuildEnrollmentFromSecret(rawSecret, issuer, accountName);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    public TwoFactorEnrollmentMaterial BuildEnrollmentFromSecret(string rawSecret, string issuer, string accountName)
    {
        if (!TryBase32Decode(rawSecret, out var secretBytes) || secretBytes.Length == 0)
            throw new ArgumentException("Two-factor secret must be a valid non-empty Base32 value.", nameof(rawSecret));

        string canonicalSecret;
        try
        {
            canonicalSecret = Base32Encode(secretBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        var normalizedIssuer = string.IsNullOrWhiteSpace(issuer)
            ? TwoFactorAuthenticationSetting.DefaultIssuer
            : issuer.Trim();

        if (string.IsNullOrWhiteSpace(accountName))
            throw new ArgumentException("Account name is required to build a TOTP enrollment.", nameof(accountName));

        var normalizedAccountName = accountName.Trim();
        var escapedIssuer = Uri.EscapeDataString(normalizedIssuer);
        var escapedAccountName = Uri.EscapeDataString(normalizedAccountName);

        var otpAuthUri =
            $"otpauth://totp/{escapedIssuer}:{escapedAccountName}?secret={canonicalSecret}&issuer={escapedIssuer}&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}";

        return new TwoFactorEnrollmentMaterial(canonicalSecret, canonicalSecret, otpAuthUri);
    }

    public TwoFactorVerificationResult Verify(string rawSecret, string code, DateTimeOffset utcNow, long? lastAcceptedTimestep)
    {
        if (!TryNormalizeCode(code, out var normalizedCode))
            return TwoFactorVerificationResult.Invalid;

        if (!TryBase32Decode(rawSecret, out var secretBytes) || secretBytes.Length == 0)
            return TwoFactorVerificationResult.Invalid;

        try
        {
            var providedBytes = Encoding.UTF8.GetBytes(normalizedCode);
            var currentStep = GetTimestep(utcNow);
            long? matchedStep = null;

            for (var offset = -MaxStepSkew; offset <= MaxStepSkew; offset++)
            {
                var step = currentStep + offset;
                if (step < 0)
                    continue;

                var candidate = ComputeCode(secretBytes, step);
                var candidateBytes = Encoding.UTF8.GetBytes(candidate);

                if (CryptographicOperations.FixedTimeEquals(candidateBytes, providedBytes))
                    matchedStep = step;
            }

            if (!matchedStep.HasValue)
                return TwoFactorVerificationResult.Invalid;

            if (lastAcceptedTimestep.HasValue && matchedStep.Value <= lastAcceptedTimestep.Value)
                return TwoFactorVerificationResult.Invalid;

            return TwoFactorVerificationResult.Matched(matchedStep.Value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    internal static long GetTimestep(DateTimeOffset utcNow)
    {
        var unixSeconds = utcNow.ToUnixTimeSeconds();
        return unixSeconds >= 0
            ? unixSeconds / PeriodSeconds
            : (unixSeconds - PeriodSeconds + 1) / PeriodSeconds;
    }

    internal static string ComputeCode(byte[] secretBytes, long timestep)
    {
        if (secretBytes == null || secretBytes.Length == 0)
            throw new ArgumentException("Secret bytes cannot be empty.", nameof(secretBytes));

        if (timestep < 0)
            throw new ArgumentOutOfRangeException(nameof(timestep), "Timestep cannot be negative.");

        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counterBytes, timestep);

        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secretBytes, counterBytes, hash);

        var offset = hash[^1] & 0x0F;
        var binaryCode =
            ((hash[offset] & 0x7F) << 24) |
            ((hash[offset + 1] & 0xFF) << 16) |
            ((hash[offset + 2] & 0xFF) << 8) |
            (hash[offset + 3] & 0xFF);

        var otp = binaryCode % CodeModulo;
        return otp.ToString("D6", CultureInfo.InvariantCulture);
    }

    internal static string Base32Encode(ReadOnlySpan<byte> data) => Base32Codec.Encode(data);

    internal static bool TryBase32Decode(string input, out byte[] bytes) => Base32Codec.TryDecode(input, out bytes);

    private static bool TryNormalizeCode(string code, out string normalized)
    {
        normalized = null;

        if (string.IsNullOrWhiteSpace(code))
            return false;

        Span<char> digits = stackalloc char[Digits];
        var count = 0;

        foreach (var ch in code)
        {
            if (char.IsWhiteSpace(ch) || ch == '-')
                continue;

            if (ch is < '0' or > '9')
                return false;

            if (count >= Digits)
                return false;

            digits[count++] = ch;
        }

        if (count != Digits)
            return false;

        normalized = new string(digits);
        return true;
    }
}
