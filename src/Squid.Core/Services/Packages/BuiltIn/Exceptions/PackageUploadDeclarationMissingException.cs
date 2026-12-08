using Squid.Message.Constants;

namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>An upload with a ticket that names no file (page mode) did not declare the file's size and SHA-256; nothing was read or stored.</summary>
public sealed class PackageUploadDeclarationMissingException() : InvalidOperationException($"This upload link names no file, so the upload must declare the file's size in bytes ({PackageUploadHeaders.SizeBytes}) and its SHA-256 as 64 hex characters ({PackageUploadHeaders.Sha256}); nothing was stored")
{
    public const string ErrorKind = "UploadDeclarationMissing";
}
