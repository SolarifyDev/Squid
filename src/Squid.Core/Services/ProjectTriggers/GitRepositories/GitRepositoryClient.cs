using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.ProjectTriggers.GitRepositories;

public record GitRepositoryReadRequest(string Url, string Branch, int? AccountId, int SpaceId);
public record GitRepositorySnapshot(string Commit, string[] ChangedPaths);

public interface IGitRepositoryClient : IScopedDependency
{
    Task ValidateAsync(GitRepositoryReadRequest request, CancellationToken ct);
    Task<GitRepositorySnapshot> ReadAsync(GitRepositoryReadRequest request, string previousCommit, CancellationToken ct);
}

public sealed class GitRepositoryClient(
    IDeploymentAccountDataProvider accounts, IAuthorizationService authorization, ICurrentUser currentUser) : IGitRepositoryClient
{
    private const string ErrorMessage = "Git repository could not be read.";

    // Standard proxy variables are preserved for git: the child process environment is otherwise cleared, which would
    // make HTTPS repositories unreachable on networks that require an operator-configured proxy.
    private static readonly string[] ProxyEnvironmentVariables =
    [
        "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy",
        "ALL_PROXY", "all_proxy", "NO_PROXY", "no_proxy"
    ];

    public async Task ValidateAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (request == null || request.SpaceId <= 0 || request.AccountId is <= 0
                || string.IsNullOrWhiteSpace(request.Url) || request.Url.Length > 2048
                || request.Url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
                || request.Url.Contains('\\') || !Uri.TryCreate(request.Url, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host)
                || !string.IsNullOrEmpty(uri.UserInfo) || request.Url.Contains('@')
                || request.Url.Contains('?') || request.Url.Contains('#')
                || !GitRepositoryTriggerConfiguration.ValidBranch(request.Branch))
                throw new InvalidOperationException(ErrorMessage);

            if (request.AccountId.HasValue)
                await ReadCredentialsAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (PermissionDeniedException) { throw; }
        catch
        {
            throw new ArgumentException(ErrorMessage);
        }
    }

    public async Task<GitRepositorySnapshot> ReadAsync(GitRepositoryReadRequest request, string previousCommit, CancellationToken ct)
    {
        try
        {
            await ValidateAsync(request, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(previousCommit) && !ValidCommit(previousCommit))
                throw new InvalidOperationException(ErrorMessage);

            var header = request.AccountId.HasValue
                ? await ReadCredentialsAsync(request, ct).ConfigureAwait(false)
                : null;
            var directory = Directory.CreateTempSubdirectory("squid-git-").FullName;
            try
            {
                var reference = "refs/heads/" + request.Branch;
                var remote = await RunGitAsync(directory, ["ls-remote", "--exit-code", "--heads", "--", request.Url, reference], header, ct).ConfigureAwait(false);
                var matches = remote.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.TrimEnd('\r').Split('\t'))
                    .Where(parts => parts.Length == 2 && parts[1] == reference).ToArray();
                if (matches.Length != 1 || !ValidCommit(matches[0][0])) throw new InvalidOperationException(ErrorMessage);
                var remoteHead = matches[0][0];
                if (string.IsNullOrEmpty(previousCommit) || remoteHead.Equals(previousCommit, StringComparison.OrdinalIgnoreCase))
                    return new GitRepositorySnapshot(remoteHead, []);

                await RunGitAsync(directory, ["init", "--bare", "--template="], header, ct).ConfigureAwait(false);
                await RunGitAsync(directory, ["fetch", "--depth=1", "--no-tags", "--", request.Url, reference], header, ct).ConfigureAwait(false);
                var head = (await RunGitAsync(directory, ["rev-parse", "--verify", "FETCH_HEAD^{commit}"], header, ct).ConfigureAwait(false)).Output.Trim();
                if (!ValidCommit(head)) throw new InvalidOperationException(ErrorMessage);

                var exists = await RunGitAsync(directory, ["cat-file", "-e", previousCommit + "^{commit}"], header, ct, allowFailure: true).ConfigureAwait(false);
                if (exists.ExitCode != 0)
                    await RunGitAsync(directory, ["fetch", "--depth=1", "--no-tags", "--", request.Url, previousCommit], header, ct).ConfigureAwait(false);

                var diff = await RunGitAsync(directory, ["diff", "--name-only", "-z", "--no-renames", previousCommit, head, "--"], header, ct).ConfigureAwait(false);
                return new GitRepositorySnapshot(head, diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (PermissionDeniedException) { throw; }
        catch (ArgumentException) { throw new ArgumentException(ErrorMessage); }
        catch
        {
            throw new InvalidOperationException(ErrorMessage);
        }
    }

    private async Task<string> ReadCredentialsAsync(GitRepositoryReadRequest request, CancellationToken ct)
    {
        if (!currentUser.IsInternal)
        {
            if (!currentUser.Id.HasValue) throw new PermissionDeniedException(Permission.AccountView, "User identity not resolved.");
            await authorization.EnsurePermissionAsync(new PermissionCheckRequest
            {
                UserId = currentUser.Id.Value,
                Permission = Permission.AccountView,
                SpaceId = request.SpaceId
            }, ct).ConfigureAwait(false);
        }

        var account = await accounts.GetAccountByIdAsync(request.AccountId.Value, ct).ConfigureAwait(false);
        if (account == null || account.SpaceId != request.SpaceId || account.AccountType != AccountType.UsernamePassword)
            throw new InvalidOperationException(ErrorMessage);
        if (!string.IsNullOrEmpty(account.EnvironmentIds))
        {
            var environments = JsonSerializer.Deserialize<int[]>(account.EnvironmentIds);
            if (environments == null || environments.Length != 0) throw new InvalidOperationException(ErrorMessage);
        }

        var credentials = DeploymentAccountCredentialsConverter.Deserialize(account.AccountType, account.Credentials) as UsernamePasswordCredentials;
        if (credentials == null || string.IsNullOrEmpty(credentials.Username) || credentials.Username.Contains(':')
            || credentials.Username.Any(char.IsControl) || string.IsNullOrEmpty(credentials.Password))
            throw new InvalidOperationException(ErrorMessage);
        return "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.Username + ":" + credentials.Password));
    }

    private static bool ValidCommit(string commit) => commit.Length is 40 or 64 && commit.All(char.IsAsciiHexDigit);

    // This command seam also permits local Git fixtures without changing the production HTTPS policy.
    internal static async Task<(int ExitCode, string Output)> RunGitAsync(
        string directory, string[] arguments, string authorizationHeader, CancellationToken ct, bool allowFailure = false)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            start.Environment.TryGetValue("PATH", out var path);
            start.Environment.TryGetValue("SystemRoot", out var systemRoot);
            start.Environment.Clear();
            if (path != null) start.Environment["PATH"] = path;
            if (systemRoot != null) start.Environment["SystemRoot"] = systemRoot;
            foreach (var proxyVariable in ProxyEnvironmentVariables)
            {
                var value = Environment.GetEnvironmentVariable(proxyVariable);
                if (!string.IsNullOrEmpty(value)) start.Environment[proxyVariable] = value;
            }
            var nullFile = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_SYSTEM"] = nullFile;
            start.Environment["GIT_CONFIG_GLOBAL"] = nullFile;
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GCM_INTERACTIVE"] = "Never";
            start.Environment["GIT_ALLOW_PROTOCOL"] = "https";
            start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
            start.Environment["LC_ALL"] = "C";
            var config = new List<(string Key, string Value)>
            {
                ("credential.helper", ""),
                ("protocol.allow", "never"),
                ("protocol.https.allow", "always"),
                ("protocol.file.allow", "never"),
                ("http.followRedirects", "false"),
                ("core.hooksPath", directory),
                ("maintenance.auto", "false"),
                ("gc.auto", "0")
            };
            if (authorizationHeader != null) config.Add(("http.extraHeader", authorizationHeader));
            start.Environment["GIT_CONFIG_COUNT"] = config.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            for (var i = 0; i < config.Count; i++)
            {
                start.Environment[$"GIT_CONFIG_KEY_{i}"] = config[i].Key;
                start.Environment[$"GIT_CONFIG_VALUE_{i}"] = config[i].Value;
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument);

            using var process = new Process { StartInfo = start };
            process.Start();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await Task.WhenAll(output, error).ConfigureAwait(false);
                throw;
            }
            await Task.WhenAll(output, error).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 && !allowFailure) throw new InvalidOperationException(ErrorMessage);
            return (process.ExitCode, await output.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch
        {
            throw new InvalidOperationException(ErrorMessage);
        }
    }
}
