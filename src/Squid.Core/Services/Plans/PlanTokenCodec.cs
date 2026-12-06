using System.Text.Json;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Writes and reads plan tokens: <c>sqp1.&lt;base64url(payload JSON)&gt;.&lt;base64url(HMAC-SHA256(K, "sqp1." + payload segment))&gt;</c> (a <see cref="SignedEnvelope"/>). Stateless:
/// the token carries everything a later apply checks, and only this server can sign it. K is derived from the JWT signing key under its own
/// <see cref="KeyInfo"/>, so a plan token is never a valid JWT, nor the reverse. Reading checks the format, the version and the signature (in
/// constant time) before it trusts anything in the payload, then the expiry.
/// </summary>
public sealed class PlanTokenCodec(JwtSymmetricKeySetting jwtKey) : ISingletonDependency
{
    public const string Prefix = "sqp1";

    public const string KeyInfo = "squid:plan-token:v1";

    private static readonly JsonSerializerOptions PayloadOptions = new() { WriteIndented = false };

    private readonly Lazy<byte[]> _key = new(() => JwtDerivedKey.Derive(jwtKey?.Value, KeyInfo));

    public string Issue(PlanTokenPayload payload) => SignedEnvelope.Write(Prefix, _key.Value, payload, PayloadOptions);

    public PlanTokenPayload Read(string token, DateTimeOffset now)
    {
        var payload = ReadSigned(token);

        if (DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt) <= now)
            throw new PlanExpiredException(DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt));

        return payload;
    }

    /// <summary>Refuses a token made by another user, with another API key (or a session's token used with a key, or the reverse), or for another space.</summary>
    public static void EnsureIssuedTo(PlanTokenPayload payload, int userId, int? apiKeyId, int spaceId)
    {
        if (payload.UserId != userId || payload.ApiKeyId != apiKeyId || payload.SpaceId != spaceId)
            throw new PlanTokenInvalidException();
    }

    private PlanTokenPayload ReadSigned(string token)
    {
        var payload = SignedEnvelope.Read<PlanTokenPayload>(Prefix, _key.Value, token, PayloadOptions);

        if (payload?.Version != PlanTokenPayload.CurrentVersion)
            throw new PlanTokenInvalidException();

        return payload;
    }
}
