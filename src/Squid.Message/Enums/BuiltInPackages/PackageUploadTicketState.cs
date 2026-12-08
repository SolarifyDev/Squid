using System.Text.Json.Serialization;

namespace Squid.Message.Enums.BuiltInPackages;

/// <summary>Where a package upload ticket is. Stored as <c>smallint</c> in <c>package_upload_ticket.state</c>; never renumber.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PackageUploadTicketState>))]
public enum PackageUploadTicketState : short
{
    /// <summary>No file stored yet (an upload may be running: see <c>isUploading</c>).</summary>
    Pending = 1,

    /// <summary>The file is stored; the ticket can never be used again.</summary>
    Uploaded = 2,

    /// <summary>The last upload was refused or broke off; nothing was stored and the same link can be used again while it lives.</summary>
    Failed = 3
}
