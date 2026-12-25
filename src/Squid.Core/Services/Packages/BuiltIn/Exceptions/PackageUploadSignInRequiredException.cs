namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>
/// An upload with a ticket that names no file (page mode) did not come from the signed-in session of the person the ticket was issued to. Such a
/// ticket binds no digest, so the ticket alone (which passed through an AI agent's context) must not decide what is stored; nothing was stored.
/// </summary>
public sealed class PackageUploadSignInRequiredException() : InvalidOperationException("This upload link names no file, so only the person it was issued to can use it, signed in to Squid: sign in as them on the upload page and send the file again; nothing was stored")
{
    public const string ErrorKind = "UploadSignInRequired";
}
