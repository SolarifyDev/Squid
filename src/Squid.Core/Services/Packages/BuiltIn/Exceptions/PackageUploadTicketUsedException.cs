namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>The upload ticket already stored a file, or another upload with it is still running; a ticket stores one file at most.</summary>
public sealed class PackageUploadTicketUsedException() : InvalidOperationException("The upload ticket was already used; a ticket uploads one file. Ask for a new one to upload again")
{
    public const string ErrorKind = "UploadTicketUsed";
}
