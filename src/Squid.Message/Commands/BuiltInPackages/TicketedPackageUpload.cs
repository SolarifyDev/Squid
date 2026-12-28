using System.Text.Json.Serialization;
using Squid.Message.Attributes;

namespace Squid.Message.Commands.BuiltInPackages;

/// <summary>What the upload endpoint knows of an upload with a one-time ticket, whatever the ticket is for.</summary>
public abstract class TicketedPackageUpload
{
    public int SpaceId { get; set; }

    [SecretField]
    public string Ticket { get; set; }

    /// <summary>The size the client announced, when it did; one other than the ticket's is refused before any byte is read.</summary>
    public long? DeclaredSizeBytes { get; set; }

    /// <summary>The file's size as the upload page declares it (<c>X-Squid-File-Size</c>); needed by a ticket that names no file, unused otherwise.</summary>
    public long? FileSizeBytes { get; set; }

    /// <summary>The file's SHA-256 as the upload page declares it (<c>X-Squid-File-Sha256</c>); needed by a ticket that names no file, unused otherwise.</summary>
    public string FileSha256 { get; set; }

    /// <summary>
    /// The user of the signed-in session (a JWT) the upload also carries, if any: a ticket that names no file uploads only for the person it was
    /// issued to, signed in. Set by the upload endpoint from the request's own authentication, never from its body; unused by other tickets.
    /// </summary>
    [JsonIgnore]
    public int? SessionUserId { get; set; }

    [JsonIgnore]
    public Stream Content { get; set; }
}
