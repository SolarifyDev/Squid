using System.IO;
using System.Linq;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;

namespace Squid.UnitTests.Services.Packages.BuiltIn;

[Collection("BuiltInStaging")]
public class UploadStagerTests
{
    private const long Limit = 1000;

    private static async Task<StagedUpload> StageAsync(byte[] bytes, long? declared = null)
    {
        return await UploadStager.StageAsync(new MemoryStream(bytes), Limit, declared, CancellationToken.None);
    }

    [Fact]
    public async Task Stage_WritesTheBytesToATempFile_AndHashesThem()
    {
        var bytes = new byte[500];

        new Random(1).NextBytes(bytes);

        var staged = await StageAsync(bytes);

        try
        {
            staged.SizeBytes.ShouldBe(500);
            staged.Sha256.ShouldBe(TestArchives.Sha256Of(bytes));
            (await File.ReadAllBytesAsync(staged.Path)).ShouldBe(bytes);
        }
        finally
        {
            File.Delete(staged.Path);
        }
    }

    [Theory]
    [InlineData(28, "no space is left on the disk")]
    [InlineData(unchecked((int)0x80070070), "no space is left on the disk")]
    [InlineData(5, "the disk could not be written")]
    public async Task ADiskThatDoesNotTakeTheFile_IsToldInSquidsWords(int systemCode, string expected)
    {
        var disk = new Mock<Stream>();
        disk.Setup(d => d.WriteAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("/var/squid/secret-folder", systemCode));

        var thrown = await Should.ThrowAsync<UploadedFileNotKeptException>(() => UploadStager.KeepAsync(disk.Object, new byte[1], CancellationToken.None));

        thrown.Message.ShouldBe($"The file arrived, but Squid could not keep it: {expected}.");
        thrown.InnerException!.Message.ShouldContain("secret-folder", customMessage: "the log has it");
    }

    // The client went away: that is the upload's end, not the disk's.
    [Fact]
    public async Task AnUploadThatBreaksOff_StaysWhatItWas()
    {
        var body = new Mock<Stream>();
        body.Setup(b => b.ReadAsync(It.IsAny<Memory<byte>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Unexpected end of request content."));

        await Should.ThrowAsync<IOException>(() => UploadStager.StageAsync(body.Object, Limit, null, CancellationToken.None));
    }

    [Fact]
    public async Task Stage_ExactlyAtTheLimit_IsAccepted()
    {
        var staged = await StageAsync(new byte[Limit]);

        File.Delete(staged.Path);

        staged.SizeBytes.ShouldBe(Limit);
    }

    [Fact]
    public async Task Stage_OneByteOverTheLimit_IsRefused()
    {
        var ex = await Should.ThrowAsync<PackageTooLargeException>(() => StageAsync(new byte[Limit + 1]));

        ex.LimitBytes.ShouldBe(Limit);
    }

    [Fact]
    public async Task Stage_OverTheLimit_AcrossManyReads_IsStillRefused()
    {
        await Should.ThrowAsync<PackageTooLargeException>(() => UploadStager.StageAsync(new SlowStream(Limit + 1), Limit, null, CancellationToken.None));
    }

    [Fact]
    public async Task Stage_AnnouncedSizeOverTheLimit_IsRefusedBeforeReading()
    {
        await Should.ThrowAsync<PackageTooLargeException>(() => StageAsync(new byte[10], declared: Limit + 1));
    }

    [Fact]
    public async Task Stage_AnnouncedSizeAtTheLimit_IsNotRefusedUpFront()
    {
        var staged = await StageAsync(new byte[10], declared: Limit);

        File.Delete(staged.Path);
    }

    [Fact]
    public async Task Stage_AnnouncedSizeThatUnderstatesTheBody_StillStopsAtTheLimit()
    {
        await Should.ThrowAsync<PackageTooLargeException>(() => StageAsync(new byte[Limit + 50], declared: 10));
    }

    [Fact]
    public async Task Stage_EmptyBody_IsRefused()
    {
        await Should.ThrowAsync<EmptyPackageUploadException>(() => StageAsync([]));
    }

    [Fact]
    public async Task Stage_Refused_LeavesNoTempFileBehind()
    {
        var before = TempFiles();

        await Should.ThrowAsync<PackageTooLargeException>(() => StageAsync(new byte[Limit + 1]));
        await Should.ThrowAsync<EmptyPackageUploadException>(() => StageAsync([]));

        TempFiles().Except(before).ShouldBeEmpty();
    }

    private static string[] TempFiles() => Directory.GetFiles(Squid.Core.Services.Common.ServerPrivateDirectory.Resolve("squid-builtin-push"), "*.upload");

    /// <summary>Yields zeros in small reads, so a limit has to be enforced across reads and not on a single buffer.</summary>
    private sealed class SlowStream(long length) : Stream
    {
        private long _served;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _served; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(Math.Min(count, 100), length - _served);

            Array.Clear(buffer, offset, n);
            _served += n;

            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
