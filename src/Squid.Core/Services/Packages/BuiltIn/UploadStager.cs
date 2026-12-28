using System.Security.Cryptography;
using Squid.Core.Services.Common;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>A pushed file as it sits in a temp file: where, how big and what its SHA-256 (lower-case hex) is.</summary>
internal sealed record StagedUpload(string Path, long SizeBytes, string Sha256);

/// <summary>Copies an upload to a temp file while hashing it and enforcing the size limit, reading the stream once and never holding the file in memory.</summary>
internal static class UploadStager
{
    private const int BufferSize = 81920;

    /// <summary>The server-private temp folder pushed files are staged in: a script running on the server must not be able to read what was pushed.</summary>
    public const string StagingFolderName = "squid-builtin-push";

    public static async Task<StagedUpload> StageAsync(Stream content, long maxBytes, long? declaredSizeBytes, CancellationToken ct)
    {
        if (declaredSizeBytes > maxBytes)
            throw new PackageTooLargeException(maxBytes);

        var path = Path.Combine(ServerPrivateDirectory.Resolve(StagingFolderName), $"{Guid.NewGuid():N}.upload");

        try
        {
            return await CopyAsync(content, path, FileMode.CreateNew, maxBytes, ct).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(path);

            throw;
        }
    }

    internal static async Task<StagedUpload> CopyAsync(Stream content, string path, FileMode mode, long maxBytes, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var file = Open(path, mode);

        var buffer = new byte[BufferSize];
        long total = 0;
        int read;

        while ((read = await content.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;

            if (total > maxBytes)
                throw new PackageTooLargeException(maxBytes);

            hash.AppendData(buffer, 0, read);

            await KeepAsync(file, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        if (total == 0)
            throw new EmptyPackageUploadException();

        return new StagedUpload(path, total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    // Unbuffered: a buffer of the file's own would put a full disk off to the moment it is closed, where the system's error takes the place of this one. The copy has a buffer already.
    private static FileStream Open(string path, FileMode mode)
    {
        try
        {
            return new FileStream(path, mode, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (UploadedFileNotKeptException.IsOfTheDisk(ex))
        {
            throw new UploadedFileNotKeptException(ex);
        }
    }

    // Apart from the read: an upload that breaks off is an IOException too, and is not the disk's fault.
    private static async Task KeepAsync(FileStream file, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        try
        {
            await file.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (UploadedFileNotKeptException.IsOfTheDisk(ex))
        {
            throw new UploadedFileNotKeptException(ex);
        }
    }
}
