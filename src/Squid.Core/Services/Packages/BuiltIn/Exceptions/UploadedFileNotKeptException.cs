namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>An uploaded file arrived, but the disk it goes to did not take it. Where the disk is and what the system said about it are in the inner exception alone.</summary>
public sealed class UploadedFileNotKeptException(IOException inner) : InvalidOperationException($"The file arrived, but Squid could not keep it: {(IsDiskFull(inner) ? "no space is left on the disk" : "the disk could not be written")}.", inner)
{
    // ENOSPC, and ERROR_DISK_FULL on Windows.
    private static bool IsDiskFull(IOException exception) => (exception.HResult & 0xFFFF) is 28 or 112;
}
