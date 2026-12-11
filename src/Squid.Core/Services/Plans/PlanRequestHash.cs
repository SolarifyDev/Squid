using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Settings.Authentication;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// The hash a plan token binds the request with: HMAC-SHA256 over the <see cref="CanonicalJson"/> of the plan as sent
/// (<c>{ v, space, operations: [{ ref, operationId, routeValues, body }] }</c>, references included literally), not over the bound messages, so
/// it does not depend on how operations are bound. Keyed, because the body may hold a secret that a plain hash would let anyone guess offline;
/// the key is derived from the JWT signing key under its own <see cref="KeyInfo"/>.
/// </summary>
public sealed class PlanRequestHash(JwtSymmetricKeySetting jwtKey) : ISingletonDependency
{
    public const string KeyInfo = "squid:plan-request-hash:v1";

    private readonly Lazy<byte[]> _key = new(() => JwtDerivedKey.Derive(jwtKey?.Value, KeyInfo));

    public string Of(int spaceId, IReadOnlyList<PlanOperationDto> operations) => Convert.ToHexString(HMACSHA256.HashData(_key.Value, Encoding.UTF8.GetBytes(CanonicalJson.Of(Document(spaceId, operations))))).ToLowerInvariant();

    /// <summary>The document hashed: a missing body or route-value map counts as an empty object, since both bind the same message.</summary>
    public static JsonObject Document(int spaceId, IReadOnlyList<PlanOperationDto> operations) => new()
    {
        ["v"] = 1,
        ["space"] = spaceId,
        ["operations"] = new JsonArray(operations.Select(Operation).ToArray<JsonNode>())
    };

    private static JsonObject Operation(PlanOperationDto operation) => new()
    {
        ["ref"] = operation.Ref,
        ["operationId"] = operation.OperationId,
        ["routeValues"] = JsonSerializer.SerializeToNode(operation.RouteValues ?? new Dictionary<string, JsonElement>()),
        ["body"] = Body(operation.Body)
    };

    private static JsonNode Body(JsonElement? body) => body is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } element ? JsonNode.Parse(element.GetRawText()) : new JsonObject();
}
