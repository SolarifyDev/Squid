using System.Text.Json;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Authentication;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Machines.Enrollment;

/// <summary>
/// Writes and reads target enrollment tickets: <c>sqe1.&lt;base64url(payload JSON)&gt;.&lt;base64url(HMAC-SHA256(K, "sqe1." + payload segment))&gt;</c>
/// (a <see cref="SignedEnvelope"/>). K is derived from the JWT signing key under its own <see cref="KeyInfo"/>, so a ticket is never a valid
/// upload ticket, plan token or JWT, nor the reverse. Its characters (base64url and dots) need no quoting in a shell or a helm value, so an
/// installer passes it exactly where it passes an API key. Stateless: that a ticket enrolls one target is kept by <see cref="ITargetEnrollmentTicketUses"/>.
/// </summary>
public sealed class TargetEnrollmentTicketCodec(JwtSymmetricKeySetting jwtKey) : ISingletonDependency
{
    public const string Prefix = "sqe1";

    public const string KeyInfo = "squid:target-enrollment-ticket:v1";

    private static readonly JsonSerializerOptions PayloadOptions = new() { WriteIndented = false };

    private readonly Lazy<byte[]> _key = new(() => JwtDerivedKey.Derive(jwtKey?.Value, KeyInfo));

    /// <summary>Whether <paramref name="credential"/> is shaped as an enrollment ticket (signed or not): the API key scheme leaves such a value alone.</summary>
    public static bool LooksLikeTicket(string credential) => credential != null && credential.StartsWith($"{Prefix}.", StringComparison.Ordinal);

    public string Issue(TargetEnrollmentTicketPayload payload) => SignedEnvelope.Write(Prefix, _key.Value, payload, PayloadOptions);

    /// <summary>The payload of a ticket this server signed, expired or not (the target it enrolled may present it again); throws for anything else.</summary>
    public TargetEnrollmentTicketPayload ReadSigned(string ticket)
    {
        var payload = SignedEnvelope.Read<TargetEnrollmentTicketPayload>(Prefix, _key.Value, ticket, PayloadOptions);

        if (payload?.Version != TargetEnrollmentTicketPayload.CurrentVersion || string.IsNullOrEmpty(payload.Id))
            throw new TargetEnrollmentTicketInvalidException();

        return payload;
    }

    public static bool IsExpired(TargetEnrollmentTicketPayload payload, DateTimeOffset now) => DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt) <= now;
}
