namespace Squid.Message.Constants;

/// <summary>
/// What the upload page declares about the file it sends with a page-mode ticket (one that names no file): its size in bytes and its SHA-256 as
/// 64 hex characters. The server checks the bytes it receives against them. A contract with the web app: never renamed.
/// </summary>
public static class PackageUploadHeaders
{
    public const string SizeBytes = "X-Squid-File-Size";

    public const string Sha256 = "X-Squid-File-Sha256";
}
