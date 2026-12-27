namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>An uploaded file arrived, but the disk it goes to did not take it. Where the disk is and what the system said about it are in the inner exception alone.</summary>
public sealed class UploadedFileNotKeptException(Exception inner) : InvalidOperationException($"The file arrived, but Squid could not keep it: {ReasonOf(inner)}.", inner)
{
    /// <summary>What the system throws when a disk takes no file. That Squid has no right to a folder is one of them, and says nothing about the rights of whoever sent the file.</summary>
    public static bool IsOfTheDisk(Exception exception) => exception is IOException or UnauthorizedAccessException;

    private static string ReasonOf(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "it has no right to write to the folder the file goes to",
        IOException io when IsDiskFull(io) => "no space is left on the disk",
        _ => "the disk could not be written"
    };

    // ENOSPC, and ERROR_DISK_FULL on Windows.
    private static bool IsDiskFull(IOException exception) => (exception.HResult & 0xFFFF) is 28 or 112;
}
