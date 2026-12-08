using System.Security.Cryptography;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// The body of a ticketed upload, read once, forward only: it counts and hashes what passes through and refuses a body that is not the file the
/// ticket names. A body longer than the ticket's size fails as soon as it passes it; a shorter one, or one of another SHA-256, fails at its end.
/// The push reads the whole body into its staging file before it stores anything, so a refused body never becomes a package version.
/// </summary>
public sealed class TicketBoundUploadStream(Stream inner, long expectedBytes, string expectedSha256) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    private long _total;

    private bool _ended;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => _total; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Accept(buffer.AsSpan(offset), inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

        return Accept(buffer.Span, read);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Accept(ReadOnlySpan<byte> buffer, int read)
    {
        if (read == 0) return End();

        _total += read;

        if (_total > expectedBytes)
            throw new PackageUploadSizeMismatchException(expectedBytes, _total);

        _hash.AppendData(buffer[..read]);

        return read;
    }

    private int End()
    {
        if (_ended) return 0;

        _ended = true;

        if (_total != expectedBytes)
            throw new PackageUploadSizeMismatchException(expectedBytes, _total);

        var actual = Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

        if (actual != expectedSha256)
            throw new PackageUploadDigestMismatchException(expectedSha256, actual);

        return 0;
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();

        base.Dispose(disposing);
    }
}
