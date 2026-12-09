using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.ProjectTriggers.GitRepositories;

namespace Squid.Core.Services.DeploymentExecution.Script;

/// <summary>
/// Reads a script file out of a Git repository at deploy time. Only anonymous HTTPS repositories are supported: the
/// command seam hardened by <see cref="GitRepositoryClient"/> allows no other protocol and there is no credential UI yet.
/// </summary>
public interface IGitScriptSourceReader : IScopedDependency
{
    /// <summary>Returns the file's text at <paramref name="scriptPath"/> in <paramref name="reference"/>.</summary>
    Task<string> ReadAsync(string repositoryUrl, string reference, string scriptPath, CancellationToken ct);
}

public sealed class GitScriptSourceReader : IGitScriptSourceReader
{
    private readonly Dictionary<string, string> _cache = new(StringComparer.Ordinal);

    public async Task<string> ReadAsync(string repositoryUrl, string reference, string scriptPath, CancellationToken ct)
    {
        var url = repositoryUrl?.Trim();
        var referenceName = reference?.Trim();
        var path = NormalizePath(scriptPath);

        if (!ValidUrl(url))
            throw new DeploymentValidationException(
                "A Git-sourced Run Script needs an absolute HTTPS repository URL without credentials, query or fragment.");

        if (!GitRepositoryTriggerConfiguration.ValidBranch(referenceName))
            throw new DeploymentValidationException(
                $"The Git reference '{reference}' is not a valid branch, tag or commit SHA.");

        if (!ValidPath(path))
            throw new DeploymentValidationException(
                $"The Git script path '{scriptPath}' is not a relative path inside the repository.");

        var key = string.Join('\n', url, referenceName, path);
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
        }

        var content = await FetchAsync(url, referenceName, path, ct).ConfigureAwait(false);

        lock (_cache)
        {
            _cache[key] = content;
        }

        return content;
    }

    private static async Task<string> FetchAsync(string url, string reference, string path, CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("squid-script-git-").FullName;

        try
        {
            var init = await GitRepositoryClient.RunGitAsync(directory, ["init", "--bare", "--template="], null, ct, allowFailure: true).ConfigureAwait(false);
            if (init.ExitCode != 0)
                throw new DeploymentValidationException("Could not prepare a temporary Git repository on the Squid server.");

            var fetch = await GitRepositoryClient.RunGitAsync(directory, ["fetch", "--depth=1", "--no-tags", "--", url, reference], null, ct, allowFailure: true).ConfigureAwait(false);
            if (fetch.ExitCode != 0)
                throw new DeploymentValidationException(
                    $"Could not fetch '{reference}' from '{url}'. Check that the repository is reachable anonymously over HTTPS and that the reference exists.");

            var head = await GitRepositoryClient.RunGitAsync(directory, ["rev-parse", "--verify", "FETCH_HEAD^{commit}"], null, ct, allowFailure: true).ConfigureAwait(false);
            var commit = head.Output.Trim();

            if (head.ExitCode != 0 || !ValidCommit(commit))
                throw new DeploymentValidationException($"Could not resolve '{reference}' to a commit in '{url}'.");

            ct.ThrowIfCancellationRequested();

            var show = await GitRepositoryClient.RunGitAsync(directory, ["show", $"{commit}:{path}"], null, ct, allowFailure: true).ConfigureAwait(false);
            if (show.ExitCode != 0)
                throw new DeploymentValidationException(
                    $"The script file '{path}' was not found at '{reference}' in '{url}'.");

            return show.Output;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string NormalizePath(string path)
        => path?.Trim().Replace('\\', '/').TrimStart('/');

    private static bool ValidUrl(string url)
        => !string.IsNullOrWhiteSpace(url) && url.Length <= 2048
            && !url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            && !url.Contains('\\') && !url.Contains('@') && !url.Contains('?') && !url.Contains('#')
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.UserInfo);

    private static bool ValidPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024) return false;
        if (path.Any(char.IsControl) || path.Contains(':')) return false;

        var segments = path.Split('/');

        return segments.All(segment => segment.Length > 0 && segment != "." && segment != "..");
    }

    private static bool ValidCommit(string commit)
        => commit.Length is 40 or 64 && commit.All(char.IsAsciiHexDigit);
}
