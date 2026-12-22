using System.Security.Cryptography;
using System.Text;
using Squid.Message.Models.Assistant.Runners;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>Making, shaping and hashing the three credentials of the runner protocol. Only hashes are stored; a hash is compared in constant time.</summary>
public static class AssistantRunnerCredentials
{
    private const int SecretBytes = 32;

    public static string NewRunnerToken() => AssistantRunnerProtocol.RunnerTokenPrefix + Secret();

    public static string NewRunToken() => AssistantRunnerProtocol.RunTokenPrefix + Secret();

    /// <summary>Like <c>ABCD-1234</c>, from a readable alphabet.</summary>
    public static string NewPairingCode()
    {
        var chars = new char[AssistantRunnerLimits.PairingCodeLength];

        for (var i = 0; i < chars.Length; i++) chars[i] = AssistantRunnerLimits.PairingAlphabet[RandomNumberGenerator.GetInt32(AssistantRunnerLimits.PairingAlphabet.Length)];

        return $"{new string(chars, 0, chars.Length / 2)}-{new string(chars, chars.Length / 2, chars.Length / 2)}";
    }

    /// <summary>The code as typed: any case, with or without the dash or spaces. Null for anything that cannot be a code.</summary>
    public static string NormalizeCode(string code)
    {
        var clean = new string((code ?? string.Empty).Where(c => c is not ('-' or ' ')).ToArray()).ToUpperInvariant();

        return clean.Length == AssistantRunnerLimits.PairingCodeLength && clean.All(AssistantRunnerLimits.PairingAlphabet.Contains) ? clean : null;
    }

    public static bool LooksLikeRunnerToken(string value) => value != null && value.StartsWith(AssistantRunnerProtocol.RunnerTokenPrefix, StringComparison.Ordinal) && value.Length <= 128;

    public static bool LooksLikeRunToken(string value) => value != null && value.StartsWith(AssistantRunnerProtocol.RunTokenPrefix, StringComparison.Ordinal) && value.Length <= 128;

    /// <summary>The lowercase hex SHA-256 of the credential (the credentials are 256-bit random, so a plain hash is enough).</summary>
    public static string Hash(string credential) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(credential ?? string.Empty)));

    public static bool HashMatches(string storedHash, string credential) => storedHash != null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(storedHash), Encoding.ASCII.GetBytes(Hash(credential)));

    /// <summary>Two stored hashes, compared in constant time.</summary>
    public static bool HashesEqual(string left, string right) => left != null && right != null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

    private static string Secret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(SecretBytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
