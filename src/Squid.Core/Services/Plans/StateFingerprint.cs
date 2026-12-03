using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// The fingerprint a plan token binds the state with: SHA-256 (hex) over the <see cref="CanonicalJson"/> of every stamped resource, de-duplicated
/// and sorted by kind then id, so the order operations name resources in does not matter. Any change to a named resource changes it.
/// </summary>
public static class StateFingerprint
{
    public static string Of(IEnumerable<StampedResource> resources)
    {
        var ordered = resources.Distinct().OrderBy(r => r.Kind).ThenBy(r => r.Id).ThenBy(r => r.Stamp, StringComparer.Ordinal);
        var document = new JsonArray(ordered.Select(Entry).ToArray<JsonNode>());

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Of(document)))).ToLowerInvariant();
    }

    private static JsonObject Entry(StampedResource resource) => new() { ["kind"] = resource.Kind.ToString(), ["id"] = resource.Id, ["stamp"] = resource.Stamp };
}
