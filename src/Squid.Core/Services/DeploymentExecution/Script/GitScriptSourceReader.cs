using System.Collections.Concurrent;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;

namespace Squid.Core.Services.DeploymentExecution.Script;

public sealed record GitScript(string Body, string Commit);

/// <summary>
/// Reads a script file out of a Git repository at deploy time. Only anonymous HTTPS repositories are supported: the
/// shared Git process only permits HTTPS and there is no credential UI yet.
/// </summary>
public interface IGitScriptSourceReader : IScopedDependency
{
    /// <summary>Returns the file's text at <paramref name="scriptPath"/> in <paramref name="reference"/>.</summary>
    Task<GitScript> ReadAsync(string repositoryUrl, string reference, string scriptPath, CancellationToken ct);
}

public sealed class GitScriptSourceReader : IGitScriptSourceReader
{
    private const int MaxScriptBytes = 1024 * 1024;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(45);
    private readonly ConcurrentDictionary<string, Lazy<Task<GitScript>>> _cache = new(StringComparer.Ordinal);
    private readonly Func<Uri, string, string, Task<GitScript>> _fetch;

    public GitScriptSourceReader(IGitRemoteReader reader)
        : this((repository, reference, path) => FetchAsync(reader, repository, reference, path)) { }

    internal GitScriptSourceReader(Func<Uri, string, string, Task<GitScript>> fetch) => _fetch = fetch;

    public async Task<GitScript> ReadAsync(string repositoryUrl, string reference, string scriptPath, CancellationToken ct)
    {
        var referenceName = reference?.Trim();

        if (!GitNames.TryParseUrl(repositoryUrl, out var repository))
            throw new DeploymentValidationException(
                "A Git-sourced Run Script needs an absolute HTTPS repository URL without credentials, query or fragment.");

        if (!GitNames.IsShortReference(referenceName))
            throw new DeploymentValidationException(
                $"The Git reference '{reference}' is not a valid branch, tag or commit SHA.");

        if (!TryNormalizeScriptPath(scriptPath, out var path))
            throw new DeploymentValidationException(
                $"The Git script path '{scriptPath}' is not a relative path inside the repository.");

        ct.ThrowIfCancellationRequested();

        var key = string.Join('\n', repository.AbsoluteUri, referenceName, path);
        Lazy<Task<GitScript>> fetch = null;
        fetch = new Lazy<Task<GitScript>>(() => FetchAndEvictAsync(key, fetch, repository, referenceName, path));

        return await _cache.GetOrAdd(key, fetch).Value.WaitAsync(ct).ConfigureAwait(false);
    }

    // The fetch never runs under a caller's token: targets that share the cache must not cancel each other's fetch, so a caller only cancels
    // its own wait. A failed fetch removes its own entry before completing, so no caller is left reusing a timed-out or faulted task.
    private async Task<GitScript> FetchAndEvictAsync(string key, Lazy<Task<GitScript>> fetch, Uri repository, string reference, string path)
    {
        try
        {
            return await _fetch(repository, reference, path).ConfigureAwait(false);
        }
        catch
        {
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<GitScript>>>(key, fetch));
            throw;
        }
    }

    private static async Task<GitScript> FetchAsync(IGitRemoteReader reader, Uri repository, string reference, string path)
    {
        using var timeout = new CancellationTokenSource(FetchTimeout);
        var token = timeout.Token;
        var url = repository.AbsoluteUri;

        try
        {
            using var fetched = await reader.FetchAsync(new GitSource(url, reference), depth: 1, token).ConfigureAwait(false);
            var commit = fetched.Revision.Commit;
            if (!GitNames.IsCommit(commit))
                throw new DeploymentValidationException($"Could not resolve '{reference}' to a commit in '{url}'.");

            var entry = await fetched.RunAsync(["ls-tree", "-z", commit, "--", ":(literal)" + path], 4096, token).ConfigureAwait(false);

            // git ls-tree exits 0 with no output when the path is absent; only a present entry names a mode to check.
            if (string.IsNullOrWhiteSpace(entry))
                throw new DeploymentValidationException($"The Git script file '{path}' was not found in '{url}' at '{reference}'.");

            var mode = entry.Split(' ', 2)[0];
            if (mode is not ("100644" or "100755"))
                throw new DeploymentValidationException($"The Git script file '{path}' must be a regular file.");

            var objectName = $"{commit}:{path}";
            var size = await fetched.RunAsync(["cat-file", "-s", objectName], 128, token).ConfigureAwait(false);
            if (!long.TryParse(size.Trim(), out var length) || length is < 0 or > MaxScriptBytes)
                throw new DeploymentValidationException($"The Git script file exceeds the {MaxScriptBytes} byte limit.");

            var script = await fetched.RunAsync(["cat-file", "blob", objectName], MaxScriptBytes, token).ConfigureAwait(false);

            if (Encoding.UTF8.GetByteCount(script) == length)
                return new GitScript(script.StartsWith('\uFEFF') ? script[1..] : script, commit);

            // The shared reader decodes stdout as UTF-8. Recover the original bytes for scripts with a non-UTF-8 BOM.
            return new GitScript(await ReadOriginalScriptAsync(fetched, objectName, length, token).ConfigureAwait(false), commit);
        }
        catch (GitSourceException ex)
        {
            throw new DeploymentValidationException(ex.Message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new DeploymentValidationException("Fetching the Git script timed out.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or (InvalidOperationException and not DeploymentValidationException))
        {
            throw new DeploymentValidationException("The Git script could not be read from the selected repository and reference.");
        }
    }

    private static async Task<string> ReadOriginalScriptAsync(GitFetchedRepository repository, string objectName, long length, CancellationToken ct)
    {
        // Git chooses a temporary name inside the bare repository. Disposing the repository cleans up the file.
        var fileName = (await repository.RunAsync(["unpack-file", objectName], 128, ct).ConfigureAwait(false)).Trim();
        if (fileName.Length == 0 || fileName != Path.GetFileName(fileName))
            throw new DeploymentValidationException("The temporary Git script file could not be read.");

        using var file = File.OpenRead(Path.Combine(repository.Directory, fileName));
        if (file.Length != length)
            throw new DeploymentValidationException("The temporary Git script file did not match the recorded size.");

        using var text = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await text.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    internal static bool TryNormalizeScriptPath(string scriptPath, out string path)
    {
        path = scriptPath?.Trim().Replace('\\', '/');

        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024) return false;
        if (path.Any(char.IsControl) || path.Contains(':')) return false;

        var segments = path.Split('/');

        return segments.All(segment => segment.Length > 0 && segment != "." && segment != "..");
    }

}
