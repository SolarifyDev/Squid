using System.Text.Json.Serialization;

namespace Squid.Message.Enums.BuiltInPackages;

/// <summary>
/// How the file of a package upload ticket is sent. Written as its name (<c>"Page"</c>), read as a name in any case or as its number; the numbers
/// are part of the ticket format, never renumber.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PackageUploadMode>))]
public enum PackageUploadMode
{
    /// <summary>The caller names the file's exact size and SHA-256 when it asks; the upload must be that file (a shell runs the curl).</summary>
    Curl = 0,

    /// <summary>
    /// For a caller without a shell: the person it was issued to, signed in to Squid, chooses the file on the upload page, which measures it in
    /// the browser and declares its size and SHA-256 with the upload; the server checks the bytes it receives against them, and stores them only
    /// for that person's own session (the ticket binds no digest). Size and SHA-256 named when asking are bound as for curl, and the ticket alone
    /// uploads that file.
    /// </summary>
    Page = 1
}
