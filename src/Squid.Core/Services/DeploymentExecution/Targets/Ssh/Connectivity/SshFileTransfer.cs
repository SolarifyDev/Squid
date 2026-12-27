using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;
using Serilog;
using Squid.Core.Services.DeploymentExecution.Exceptions;

namespace Squid.Core.Services.DeploymentExecution.Ssh;

public static class SshFileTransfer
{
    /// <summary>Octal digits as SSH.NET takes them (700 is rwx------): the script, which carries the substituted sensitive values, is the deploying account's alone.</summary>
    public const short ExecutablePrivateFile = 700;

    /// <summary>As <see cref="ExecutablePrivateFile"/>, for a file that is only read (rw-------).</summary>
    public const short PrivateFile = 600;

    public static void UploadBytes(ISftpClient client, byte[] data, string remotePath)
    {
        SshRetryHelper.ExecuteWithRetry(() =>
        {
            EnsureParentDirectoryExists(client, remotePath);

            using var stream = new MemoryStream(data);
            client.UploadFile(stream, remotePath, canOverride: true);

            Log.Debug("[SSH] Uploaded {Bytes} bytes to {RemotePath}", data.Length, remotePath);
        }, SshTransientErrorDetector.IsTransient);
    }

    /// <summary>Restricts the still empty file before its content is sent, so the content is never readable by others. When the server refuses that, nothing is sent and the step fails.</summary>
    public static void UploadPrivateBytes(ISftpClient client, byte[] data, string remotePath)
    {
        UploadBytes(client, [], remotePath);
        RestrictToOwner(client, remotePath);
        UploadBytes(client, data, remotePath);
    }

    private static void RestrictToOwner(ISftpClient client, string remotePath)
    {
        try
        {
            SshRetryHelper.ExecuteWithRetry(() => client.ChangePermissions(remotePath, PrivateFile), SshTransientErrorDetector.IsTransient);
        }
        catch (Exception ex) when (!SshTransientErrorDetector.IsTransient(ex))
        {
            Log.Warning(ex, "[SSH] Could not restrict {RemotePath} to its owner; its content was not sent", remotePath);

            throw new DeploymentScriptException($"The server does not let '{remotePath}' be made readable by the deploying account only, so the script's variables were not sent. Allow the account to change permissions over SFTP (chmod, SETSTAT) in its work folder, then deploy again. The server said: {ex.Message}");
        }
    }

    public static void UploadFile(SftpClient client, Stream source, string remotePath)
    {
        SshRetryHelper.ExecuteWithRetry(() =>
        {
            EnsureParentDirectoryExists(client, remotePath);

            client.UploadFile(source, remotePath, canOverride: true);

            Log.Debug("[SSH] Uploaded file to {RemotePath}", remotePath);
        }, SshTransientErrorDetector.IsTransient);
    }

    public static void UploadBytesVerified(SftpClient sftp, SshClient ssh, byte[] data, string remotePath)
    {
        UploadBytes(sftp, data, remotePath);

        var localHash = ComputeLocalSha256(data);
        var remoteHash = CalculateRemoteSha256(ssh, remotePath);

        if (!string.IsNullOrEmpty(remoteHash) && !string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SHA-256 checksum mismatch for {remotePath}: local={localHash}, remote={remoteHash}");
    }

    public static byte[] DownloadFile(SftpClient client, string remotePath)
    {
        using var stream = new MemoryStream();
        client.DownloadFile(remotePath, stream);

        return stream.ToArray();
    }

    public static string CalculateRemoteSha256(SshClient ssh, string remotePath)
    {
        try
        {
            var result = SshRemoteShellExecutor.Execute(ssh, BuildSha256Command(remotePath), TimeSpan.FromSeconds(10));

            if (result.ExitCode != 0) return string.Empty;

            return result.Output.Trim().ToLowerInvariant();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[SSH] Failed to calculate remote SHA-256 for {RemotePath}", remotePath);
            return string.Empty;
        }
    }

    internal static string BuildSha256Command(string remotePath) => $"sha256sum -- {SshShell.Quote(remotePath)} | awk '{{ print $1 }}'";

    internal static string ComputeLocalSha256(byte[] data)
    {
        var hashBytes = SHA256.HashData(data);

        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public static void EnsureDirectoryExists(ISftpClient client, string remotePath)
    {
        if (string.IsNullOrEmpty(remotePath)) return;

        foreach (var path in GetDirectoryCreationPaths(remotePath))
        {
            if (!DirectoryExists(client, path))
            {
                client.CreateDirectory(path);
                Log.Debug("[SSH] Created remote directory: {Path}", path);
            }
        }
    }

    /// <summary>Best effort by design: a server that refuses SETSTAT must not fail a deployment that worked before, but the unrestricted file is logged loudly.</summary>
    public static void SetPermissions(SftpClient client, string remotePath, short mode)
    {
        try
        {
            client.ChangePermissions(remotePath, mode);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[SSH] Could not restrict {RemotePath} to mode {Mode}; it keeps the server's default permissions", remotePath, mode);
        }
    }

    internal static IReadOnlyList<string> GetDirectoryCreationPaths(string remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath))
            return Array.Empty<string>();

        var normalizedPath = remotePath.Replace('\\', '/');
        var isAbsolute = normalizedPath.StartsWith("/", StringComparison.Ordinal);
        var parts = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
            return Array.Empty<string>();

        var paths = new List<string>(parts.Length);
        var current = isAbsolute ? "/" : string.Empty;

        foreach (var part in parts)
        {
            current = current switch
            {
                "/" => $"/{part}",
                "" => part,
                _ => $"{current}/{part}"
            };

            paths.Add(current);
        }

        return paths;
    }

    private static void EnsureParentDirectoryExists(ISftpClient client, string remotePath)
    {
        var lastSlash = remotePath.LastIndexOf('/');
        if (lastSlash <= 0) return;

        var parentDir = remotePath[..lastSlash];
        EnsureDirectoryExists(client, parentDir);
    }

    private static bool DirectoryExists(ISftpClient client, string path)
    {
        try
        {
            var attrs = client.GetAttributes(path);
            return attrs.IsDirectory;
        }
        catch (SftpPathNotFoundException)
        {
            return false;
        }
    }
}
