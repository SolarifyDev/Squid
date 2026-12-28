using System.Text.Json;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Authentication;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// Writes and reads package upload tickets: <c>squ1.&lt;base64url(payload JSON)&gt;.&lt;base64url(HMAC-SHA256(K, "squ1." + payload segment))&gt;</c>
/// (a <see cref="SignedEnvelope"/>). K is derived from the JWT signing key under its own <see cref="KeyInfo"/>, so a ticket is never a valid plan
/// token or JWT, nor the reverse. Reading checks the format, the version and the signature (in constant time) before it trusts anything in the
/// payload, then the expiry. Stateless: that a ticket is used once is kept by <see cref="IPackageUploadTicketUses"/>.
/// </summary>
public sealed class PackageUploadTicketCodec(JwtSymmetricKeySetting jwtKey) : ISingletonDependency
{
    public const string Prefix = "squ1";

    public const string KeyInfo = "squid:package-upload-ticket:v1";

    /// <summary>How long a ticket can be used after it was issued.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions PayloadOptions = new() { WriteIndented = false };

    private readonly Lazy<byte[]> _key = new(() => JwtDerivedKey.Derive(jwtKey?.Value, KeyInfo));

    public string Issue(PackageUploadTicketPayload payload) => SignedEnvelope.Write(Prefix, _key.Value, payload, PayloadOptions);

    public PackageUploadTicketPayload Read(string ticket, DateTimeOffset now)
    {
        var payload = ReadSigned(ticket);

        if (DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt) <= now)
            throw new PackageUploadTicketExpiredException(DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt));

        return payload;
    }

    /// <summary>The payload of a ticket this server signed, expired or not (who it was issued to); throws for anything else.</summary>
    public PackageUploadTicketPayload ReadSigned(string ticket)
    {
        var payload = SignedEnvelope.Read<PackageUploadTicketPayload>(Prefix, _key.Value, ticket, PayloadOptions);

        if (payload?.Version != PackageUploadTicketPayload.CurrentVersion || string.IsNullOrEmpty(payload.Id))
            throw new PackageUploadTicketInvalidException();

        return payload;
    }

    /// <summary>Refuses a ticket issued to another user, for another space or for another app (0 for the space's packages) than the upload is sent as and to. Its API key is bound by the signature and checked when the ticket authenticates.</summary>
    public static void EnsureIssuedTo(PackageUploadTicketPayload payload, int? userId, int spaceId, int projectId)
    {
        if (payload.UserId != userId || payload.SpaceId != spaceId || payload.ProjectId != projectId)
            throw new PackageUploadTicketInvalidException();
    }
}
