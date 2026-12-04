namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>
/// The upload ticket is malformed, of another version, not signed by this server, or not issued to this caller and space. The message never says
/// which, so the answer cannot be used to probe tickets. The cure is a new ticket.
/// </summary>
public sealed class PackageUploadTicketInvalidException() : InvalidOperationException("The upload ticket is not valid; ask for a new one")
{
    public const string ErrorKind = "UploadTicketInvalid";
}
