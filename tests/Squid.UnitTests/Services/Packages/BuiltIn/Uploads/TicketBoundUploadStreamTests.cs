using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Uploads;

public class TicketBoundUploadStreamTests
{
    private static readonly byte[] File = Enumerable.Range(0, 100_000).Select(i => (byte)(i % 251)).ToArray();

    private static readonly string FileSha = Convert.ToHexString(SHA256.HashData(File)).ToLowerInvariant();

    [Fact]
    public async Task TheFileTheTicketNames_PassesThroughUnchanged()
    {
        var copy = await ReadAllAsync(new TicketBoundUploadStream(new MemoryStream(File), File.Length, FileSha));

        copy.ShouldBe(File);
    }

    [Fact]
    public async Task ALongerBody_FailsAsSoonAsItPassesTheSize_NotAtItsEnd()
    {
        var source = new MemoryStream(File);
        var bound = new TicketBoundUploadStream(source, 10_000, FileSha);

        var refused = await Should.ThrowAsync<PackageUploadSizeMismatchException>(() => ReadAllAsync(bound, bufferSize: 4096));

        refused.ExpectedBytes.ShouldBe(10_000);
        source.Position.ShouldBeLessThan(File.Length, "the rest of the body is never read");
    }

    [Fact]
    public async Task AShorterBody_FailsAtItsEnd()
    {
        var refused = await Should.ThrowAsync<PackageUploadSizeMismatchException>(() => ReadAllAsync(new TicketBoundUploadStream(new MemoryStream(File), File.Length + 1, FileSha)));

        refused.ActualBytes.ShouldBe(File.Length);
    }

    [Fact]
    public async Task AnEmptyBody_FailsAsTheWrongSize()
    {
        await Should.ThrowAsync<PackageUploadSizeMismatchException>(() => ReadAllAsync(new TicketBoundUploadStream(new MemoryStream(), File.Length, FileSha)));
    }

    [Fact]
    public async Task TheRightSize_WithOtherContent_FailsAsTheWrongDigest()
    {
        var other = (byte[])File.Clone();
        other[^1] ^= 0xFF;

        var refused = await Should.ThrowAsync<PackageUploadDigestMismatchException>(() => ReadAllAsync(new TicketBoundUploadStream(new MemoryStream(other), File.Length, FileSha)));

        refused.ExpectedSha256.ShouldBe(FileSha);
        refused.ActualSha256.ShouldBe(Convert.ToHexString(SHA256.HashData(other)).ToLowerInvariant());
    }

    [Fact]
    public void TheSynchronousRead_ChecksTheSame()
    {
        var bound = new TicketBoundUploadStream(new MemoryStream(File), File.Length, new string('0', 64));
        var buffer = new byte[8192];

        Should.Throw<PackageUploadDigestMismatchException>(() => { while (bound.Read(buffer, 0, buffer.Length) > 0) { } });
    }

    [Fact]
    public void ItIsReadOnly_ForwardOnly()
    {
        var bound = new TicketBoundUploadStream(new MemoryStream(File), File.Length, FileSha);

        bound.CanRead.ShouldBeTrue();
        bound.CanSeek.ShouldBeFalse();
        bound.CanWrite.ShouldBeFalse();
        Should.Throw<NotSupportedException>(() => bound.Write(new byte[1], 0, 1));
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, int bufferSize = 81920)
    {
        var output = new MemoryStream();
        var buffer = new byte[bufferSize];
        int read;

        while ((read = await stream.ReadAsync(buffer.AsMemory())) > 0) output.Write(buffer, 0, read);

        return output.ToArray();
    }
}
