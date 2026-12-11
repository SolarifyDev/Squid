namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>The uploaded file's SHA-256 is not the one its ticket names; nothing was stored and the ticket can be used again.</summary>
public sealed class PackageUploadDigestMismatchException(string expectedSha256, string actualSha256) : InvalidOperationException($"The upload's SHA-256 is {actualSha256} but the ticket is for {expectedSha256}; nothing was stored")
{
    public const string ErrorKind = "UploadDigestMismatch";

    public string ExpectedSha256 { get; } = expectedSha256;

    public string ActualSha256 { get; } = actualSha256;
}
