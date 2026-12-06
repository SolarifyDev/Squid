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
    /// <summary>
    /// With <paramref name="operationStamps"/> (by operation index: what an operation's own checks found, <c>IOperationStateStamper</c>) each is an entry
    /// too; without any, the fingerprint is exactly the one of the resources alone.
    /// </summary>
    public static string Of(IEnumerable<StampedResource> resources, IReadOnlyDictionary<int, string> operationStamps = null)
    {
        var ordered = resources.Distinct().OrderBy(r => r.Kind).ThenBy(r => r.Id).ThenBy(r => r.Stamp, StringComparer.Ordinal);
        var operations = (operationStamps ?? new Dictionary<int, string>()).OrderBy(s => s.Key).Select(s => new JsonObject { ["operation"] = s.Key, ["stamp"] = s.Value });
        var document = new JsonArray(ordered.Select(Entry).Concat(operations).ToArray<JsonNode>());

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Of(document)))).ToLowerInvariant();
    }

    private static JsonObject Entry(StampedResource resource) => new() { ["kind"] = resource.Kind.ToString(), ["id"] = resource.Id, ["stamp"] = resource.Stamp };
}
