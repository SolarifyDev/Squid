using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Serilog;

namespace Squid.Core.Services.Git;

internal static class GitProcess
{
    private const string ErrorMessage = "Git repository could not be read.";

    // Standard proxy variables are preserved for git: the child process environment is otherwise cleared, which would
    // make HTTPS repositories unreachable on networks that require an operator-configured proxy.
    private static readonly string[] ProxyEnvironmentVariables =
    [
        "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy",
        "ALL_PROXY", "all_proxy", "NO_PROXY", "no_proxy"
    ];

    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);

    internal static bool IsHttpsRepositoryUrl(string url) => !string.IsNullOrWhiteSpace(url) && url.Length <= 2048
        && !url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        && url.IndexOfAny(['\\', '@', '?', '#']) < 0
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.UserInfo);

    internal static bool IsShortReference(string branch) => !string.IsNullOrWhiteSpace(branch) && branch.Length <= 255
        && !branch.StartsWith('-') && !branch.StartsWith('/') && !branch.StartsWith("refs/", StringComparison.Ordinal)
        && !branch.EndsWith('/') && !branch.EndsWith('.') && !branch.Contains("..") && !branch.Contains("@{")
        && branch != "@" && !branch.Split('/').Any(p => p.Length == 0 || p.StartsWith('.') || p.EndsWith(".lock", StringComparison.Ordinal))
        && !branch.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "~^:?*[\\".Contains(c));

    internal static bool IsCommit(string value) => value != null && value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);

    internal static void DeleteTemporaryRepository(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Could not remove temporary Git repository ({ErrorType})", ex.GetType().Name);
        }
    }

    internal static async Task<(int ExitCode, string Output)> RunAsync(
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
                await Task.WhenAll(output, error).WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Kill can fail with more than InvalidOperationException (a tree kill aggregates child failures, a missing binary raises
                // Win32Exception), and a failed kill must not replace the cancellation the caller is waiting on.
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException) { }
                await WaitForExitQuietlyAsync(process).ConfigureAwait(false);
                await DrainQuietlyAsync(output, error).ConfigureAwait(false);
                throw;
            }
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 && !allowFailure)
            {
                var host = arguments.Select(value => Uri.TryCreate(value, UriKind.Absolute, out var uri)
                    && uri.Scheme == Uri.UriSchemeHttps ? uri.IdnHost : null).FirstOrDefault(value => value != null);
                Log.Warning("Git {Command} failed for {Host} with exit code {ExitCode}", arguments[0], host, process.ExitCode);
                throw new InvalidOperationException(ErrorMessage);
            }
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

    // Bounded and silent: a process that survived the kill attempt, or a stream that faulted while it was killed, must not replace the
    // cancellation the caller is waiting on.
    private static async Task WaitForExitQuietlyAsync(Process process)
    {
        try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(CleanupTimeout).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static async Task DrainQuietlyAsync(Task<string> output, Task error)
    {
        try { await Task.WhenAll(output, error).WaitAsync(CleanupTimeout).ConfigureAwait(false); }
        catch (Exception) { }
    }
}
