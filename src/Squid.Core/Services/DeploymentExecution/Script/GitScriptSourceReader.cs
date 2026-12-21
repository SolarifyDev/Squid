using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Squid.Core.Services.DeploymentExecution.Exceptions;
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
    private readonly Func<Uri, string, string, Task<string>> _fetch;

    public GitScriptSourceReader() : this(FetchAsync) { }

    internal GitScriptSourceReader(Func<Uri, string, string, Task<string>> fetch) => _fetch = fetch;

    public async Task<string> ReadAsync(string repositoryUrl, string reference, string scriptPath, CancellationToken ct)
    {
        var url = repositoryUrl?.Trim();
        var referenceName = reference?.Trim();

        if (!GitProcess.IsHttpsRepositoryUrl(url))
            throw new DeploymentValidationException(
                "A Git-sourced Run Script needs an absolute HTTPS repository URL without credentials, query or fragment.");

        if (!GitProcess.IsShortReference(referenceName))
            throw new DeploymentValidationException(
                $"The Git reference '{reference}' is not a valid branch, tag or commit SHA.");

        if (!TryNormalizeScriptPath(scriptPath, out var path))
            throw new DeploymentValidationException(
                $"The Git script path '{scriptPath}' is not a relative path inside the repository.");

        ct.ThrowIfCancellationRequested();

        var parsed = new Uri(url);
        var repository = new UriBuilder(parsed) { Host = parsed.IdnHost.TrimEnd('.') }.Uri;
        var key = string.Join('\n', repository.AbsoluteUri, referenceName, path);
        Lazy<Task<string>> fetch = null;
        fetch = new Lazy<Task<string>>(() => FetchAndEvictAsync(key, fetch, repository, referenceName, path));

        return await _cache.GetOrAdd(key, fetch).Value.WaitAsync(ct).ConfigureAwait(false);
    }

    // The fetch never runs under a caller's token: targets that share the cache must not cancel each other's fetch, so a caller only cancels
    // its own wait. A failed fetch removes its own entry before completing, so no caller is left reusing a timed-out or faulted task.
    private async Task<string> FetchAndEvictAsync(string key, Lazy<Task<string>> fetch, Uri repository, string reference, string path)
    {
        try
        {
            return await _fetch(repository, reference, path).ConfigureAwait(false);
        }
        catch
        {
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, fetch));
            throw;
        }
    }

    private static async Task<IPAddress[]> ResolveAllowedAddressesAsync(Uri repository, GitRepositoryOptions options, string proxyHint, CancellationToken ct)
    {
        var name = repository.IdnHost;

        IPAddress[] addresses;

        try
        {
            addresses = await Dns.GetHostAddressesAsync(name, ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            throw new DeploymentValidationException($"The Git repository host '{name}' could not be resolved.{proxyHint}");
        }

        if (addresses.Length == 0)
            throw new DeploymentValidationException($"The Git repository host '{name}' could not be resolved.{proxyHint}");

        if (addresses.Any(address => GitProcess.IsDeniedAddress(address, options)))
            throw new DeploymentValidationException(
                $"The Git repository host '{name}' resolves to an address that Run Script does not allow.");

        return addresses;
    }

    private static async Task<string> FetchAsync(Uri repository, string reference, string path)
    {
        using var timeout = new CancellationTokenSource(FetchTimeout);
        var token = timeout.Token;
        var url = repository.AbsoluteUri;
        var options = GitRepositoryOptions.FromEnvironment();
        // Only operator-approved repositories may use the configured proxy.
        var useProxy = options.AllowsHost(repository.IdnHost);
        var proxyHint = !useProxy && GitProcess.HasHttpsProxy()
            ? $" If this trusted repository requires the server's HTTPS proxy, ask the administrator to add its host to {GitRepositoryOptions.AllowedHostsEnvVar}."
            : string.Empty;
        var directory = Directory.CreateTempSubdirectory("squid-script-git-").FullName;

        try
        {
            string resolve = null;

            if (!useProxy && !IPAddress.TryParse(repository.IdnHost, out _))
            {
                var addresses = await ResolveAllowedAddressesAsync(repository, options, proxyHint, token).ConfigureAwait(false);
                var supportedConfig = await GitProcess.RunAsync(directory, ["help", "--config"], null, token).ConfigureAwait(false);

                if (!supportedConfig.Output.Split('\n').Any(line => string.Equals(line.Trim(), "http.curloptResolve", StringComparison.OrdinalIgnoreCase)))
                    throw new DeploymentValidationException($"The installed Git must support http.curloptResolve to fetch Run Script repositories by hostname.{proxyHint}");

                resolve = GitProcess.CurlResolveEntry(repository, addresses);
            }

            var init = await GitProcess.RunAsync(directory, ["init", "--bare", "--template="], null, token, allowFailure: true).ConfigureAwait(false);
            if (init.ExitCode != 0)
                throw new DeploymentValidationException("Could not prepare a temporary Git repository on the Squid server.");

            var fetch = await GitProcess.RunAsync(directory, ["fetch", "--depth=1", "--no-tags", "--", url, reference], null, token,
                allowFailure: true, useProxy: useProxy, resolve: resolve).ConfigureAwait(false);
            if (fetch.ExitCode != 0)
                throw new DeploymentValidationException(
                    $"Could not fetch '{reference}' from '{url}'. Check that the repository is reachable anonymously over HTTPS and that the reference exists.{proxyHint}");

            var head = await GitProcess.RunAsync(directory, ["rev-parse", "--verify", "FETCH_HEAD^{commit}"], null, token, allowFailure: true).ConfigureAwait(false);
            var commit = head.Output.Trim();

            if (head.ExitCode != 0 || !GitProcess.IsCommit(commit))
                throw new DeploymentValidationException($"Could not resolve '{reference}' to a commit in '{url}'.");

            var entry = await GitProcess.RunAsync(directory,
                ["ls-tree", "-z", commit, "--", ":(literal)" + path], null, token).ConfigureAwait(false);

            // git ls-tree exits 0 with no output when the path is absent; only a present entry names a mode to check.
            if (string.IsNullOrWhiteSpace(entry.Output))
                throw new DeploymentValidationException($"The Git script file '{path}' was not found in '{url}' at '{reference}'.");

            var mode = entry.Output.Split(' ', 2)[0];
            if (mode is not ("100644" or "100755"))
                throw new DeploymentValidationException($"The Git script file '{path}' must be a regular file.");

            var objectName = $"{commit}:{path}";
            var size = await GitProcess.RunAsync(directory, ["cat-file", "-s", objectName], null, token).ConfigureAwait(false);
            if (!long.TryParse(size.Output.Trim(), out var length) || length > MaxScriptBytes)
                throw new DeploymentValidationException($"The Git script file exceeds the {MaxScriptBytes} byte limit.");

            return (await GitProcess.RunAsync(directory, ["cat-file", "blob", objectName], null, token).ConfigureAwait(false)).Output;
        }
        catch (OperationCanceledException)
        {
            // Only this fetch's own timeout cancels the token (a caller cancels its wait instead), so this is always the timeout outcome.
            throw new DeploymentValidationException($"Fetching the Git script timed out.{proxyHint}");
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

    internal static bool TryNormalizeScriptPath(string scriptPath, out string path)
    {
        path = scriptPath?.Trim().Replace('\\', '/');

        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024) return false;
        if (path.Any(char.IsControl) || path.Contains(':')) return false;

        var segments = path.Split('/');

        return segments.All(segment => segment.Length > 0 && segment != "." && segment != "..");
    }

}
