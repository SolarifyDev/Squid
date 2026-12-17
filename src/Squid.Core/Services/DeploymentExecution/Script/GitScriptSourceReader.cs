using Squid.Core.Services.DeploymentExecution.Exceptions;
using System.Collections.Concurrent;
using Squid.Core.Services.Git;

namespace Squid.Core.Services.DeploymentExecution.Script;

/// <summary>
/// Reads a script file out of a Git repository at deploy time. Only anonymous HTTPS repositories are supported: the
/// shared Git process only permits HTTPS and there is no credential UI yet.
/// </summary>
public interface IGitScriptSourceReader : IScopedDependency
{
    /// <summary>Returns the file's text at <paramref name="scriptPath"/> in <paramref name="reference"/>.</summary>
    Task<string> ReadAsync(string repositoryUrl, string reference, string scriptPath, CancellationToken ct);
}

public sealed class GitScriptSourceReader : IGitScriptSourceReader
{
    private const int MaxScriptBytes = 1024 * 1024;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(45);
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _cache = new(StringComparer.Ordinal);

    public async Task<string> ReadAsync(string repositoryUrl, string reference, string scriptPath, CancellationToken ct)
    {
        var url = repositoryUrl?.Trim();
        var referenceName = reference?.Trim();
        var path = NormalizePath(scriptPath);

        if (!GitProcess.IsHttpsRepositoryUrl(url))
            throw new DeploymentValidationException(
                "A Git-sourced Run Script needs an absolute HTTPS repository URL without credentials, query or fragment.");

        if (!GitProcess.IsShortReference(referenceName))
            throw new DeploymentValidationException(
                $"The Git reference '{reference}' is not a valid branch, tag or commit SHA.");

        if (!ValidPath(path))
            throw new DeploymentValidationException(
                $"The Git script path '{scriptPath}' is not a relative path inside the repository.");

        var key = string.Join('\n', url, referenceName, path);
        var fetch = _cache.GetOrAdd(key, _ => new Lazy<Task<string>>(() => FetchAsync(url, referenceName, path, ct)));

        try { return await fetch.Value.WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            if (fetch.Value.IsCompleted && !fetch.Value.IsCompletedSuccessfully)
                _cache.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, fetch));
            throw;
        }
    }

    private static async Task<string> FetchAsync(string url, string reference, string path, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FetchTimeout);
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("squid-script-git-").FullName;

        try
        {
            var init = await GitProcess.RunAsync(directory, ["init", "--bare", "--template="], null, token, allowFailure: true).ConfigureAwait(false);
            if (init.ExitCode != 0)
                throw new DeploymentValidationException("Could not prepare a temporary Git repository on the Squid server.");

            var fetch = await GitProcess.RunAsync(directory, ["fetch", "--depth=1", "--no-tags", "--", url, reference], null, token, allowFailure: true).ConfigureAwait(false);
            if (fetch.ExitCode != 0)
                throw new DeploymentValidationException(
                    $"Could not fetch '{reference}' from '{url}'. Check that the repository is reachable anonymously over HTTPS and that the reference exists.");

            var head = await GitProcess.RunAsync(directory, ["rev-parse", "--verify", "FETCH_HEAD^{commit}"], null, token, allowFailure: true).ConfigureAwait(false);
            var commit = head.Output.Trim();

            if (head.ExitCode != 0 || !GitProcess.IsCommit(commit))
                throw new DeploymentValidationException($"Could not resolve '{reference}' to a commit in '{url}'.");

            var entry = await GitProcess.RunAsync(directory,
                ["ls-tree", "-z", commit, "--", ":(literal)" + path], null, token).ConfigureAwait(false);
            var mode = entry.Output.Split(' ', 2)[0];
            if (mode is not ("100644" or "100755"))
                throw new DeploymentValidationException($"The Git script file '{path}' must be a regular file.");

            var objectName = $"{commit}:{path}";
            var size = await GitProcess.RunAsync(directory, ["cat-file", "-s", objectName], null, token).ConfigureAwait(false);
            if (!long.TryParse(size.Output.Trim(), out var length) || length > MaxScriptBytes)
                throw new DeploymentValidationException($"The Git script file exceeds the {MaxScriptBytes} byte limit.");

            return (await GitProcess.RunAsync(directory, ["cat-file", "blob", objectName], null, token).ConfigureAwait(false)).Output;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DeploymentValidationException("Fetching the Git script timed out.");
        }
        catch (InvalidOperationException ex) when (ex is not DeploymentValidationException)
        {
            throw new DeploymentValidationException("The Git script could not be read from the selected repository and reference.");
        }
        finally
        {
            GitProcess.DeleteTemporaryRepository(directory);
        }
    }

    private static string NormalizePath(string path)
        => path?.Trim().Replace('\\', '/').TrimStart('/');

    private static bool ValidPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024) return false;
        if (path.Any(char.IsControl) || path.Contains(':')) return false;

        var segments = path.Split('/');

        return segments.All(segment => segment.Length > 0 && segment != "." && segment != "..");
    }

}
