using System.Security.Cryptography;
using System.Text;
using Squid.Core.Services.Security;

namespace Squid.Core.Services.Publishing.PublicValueChecks;

/// <summary>Tells whether two public values are the same without keeping either, with a key only this installation has.</summary>
internal interface IPublicValueHasher : IScopedDependency
{
    /// <summary>Tells one key from another, so that what was hashed with an earlier one is not taken for known. Null when the installation has no key: then nothing is hashed.</summary>
    string KeyMark { get; }

    /// <summary>One hash over the space, the package, the name and the value, so none of them can be exchanged. Null when the installation has no key.</summary>
    string Of(int spaceId, string packageId, string name, string value);
}

internal sealed class PublicValueHasher(IMasterKeyProvider keys) : IPublicValueHasher
{
    /// <summary>Keeps these hashes apart from every other use of the key. Stored hashes depend on it, so it never changes.</summary>
    public const string Purpose = "squid-public-build-value";

    private readonly Lazy<byte[]> _key = new(() => keys.GetActiveKey()?.KeyMaterial is { } key && key.Any(b => b != 0) ? key : null);

    public string KeyMark => Hash("key");

    public string Of(int spaceId, string packageId, string name, string value) => Hash("value", spaceId.ToString(System.Globalization.CultureInfo.InvariantCulture), packageId.ToLowerInvariant(), name, value);

    // Each part with its length before it, so that no two different sets of parts read the same.
    private string Hash(params string[] parts)
    {
        if (_key.Value == null) return null;

        var text = string.Concat(parts.Prepend(Purpose).Select(p => $"{p.Length}:{p}"));

        return Convert.ToHexString(HMACSHA256.HashData(_key.Value, Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
