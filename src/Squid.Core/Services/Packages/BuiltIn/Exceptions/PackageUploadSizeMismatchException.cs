namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>The uploaded file is not the size its ticket names; nothing was stored and the ticket can be used again.</summary>
public sealed class PackageUploadSizeMismatchException(long expectedBytes, long actualBytes) : InvalidOperationException($"The upload is {actualBytes} bytes but the ticket is for a file of {expectedBytes} bytes; nothing was stored")
{
    public const string ErrorKind = "UploadSizeMismatch";

    public long ExpectedBytes { get; } = expectedBytes;

    public long ActualBytes { get; } = actualBytes;
}
