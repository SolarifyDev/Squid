using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Serilog;

namespace Squid.Core.Services.Git;

internal static class GitProcess
{
    private const string ErrorMessage = "Git repository could not be read.";

    private static readonly string[] HttpsProxyEnvironmentVariables = ["HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy"];

    // Proxy variables are passed through when the operator trusts Git to use the configured proxy.
    private static readonly string[] ProxyEnvironmentVariables =
    [
        .. HttpsProxyEnvironmentVariables, "HTTP_PROXY", "http_proxy", "NO_PROXY", "no_proxy"
    ];

    // Enterprise Git servers with a private CA and container temp mounts are configured through the environment, so the variables that
    // carry them must survive the otherwise-cleared child environment.
    private static readonly string[] PreservedEnvironmentVariables =
    [
        "SSL_CERT_FILE", "SSL_CERT_DIR", "GIT_SSL_CAINFO", "GIT_SSL_CAPATH",
        "TMPDIR", "TEMP", "TMP"
    ];

    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private static readonly IPAddress[] MetadataAddresses =
        [IPAddress.Parse("100.100.100.200"), IPAddress.Parse("168.63.129.16"), IPAddress.Parse("fd00:ec2::254")];

    internal static bool HasHttpsProxy() => HttpsProxyEnvironmentVariables
        .Any(variable => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)));

    internal static bool IsHttpsRepositoryUrl(string url) => IsHttpsRepositoryUrl(url, GitRepositoryOptions.FromEnvironment());

    internal static bool IsHttpsRepositoryUrl(string url, GitRepositoryOptions options)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return false;
        if (url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return false;
        if (url.IndexOfAny(['\\', '@', '?', '#']) >= 0) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)) return false;

        // A literal loopback or link-local host is refused here, before any process runs: a step editor must not read a repository from the
        // server itself or from a cloud metadata endpoint. Named hosts are resolved and checked at execution time.
        var host = uri.IdnHost.TrimEnd('.');
        if (options.AllowsHost(host)) return true;
        if (!options.AllowLoopback && (uri.IsLoopback || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))) return false;

        return !IPAddress.TryParse(host, out var address) || !IsDeniedAddress(address, options);
    }

    internal static bool IsDeniedAddress(IPAddress address, GitRepositoryOptions options)
    {
        var candidate = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        if (IsLoopback(candidate)) return !options.AllowLoopback;

        return IsLinkLocal(candidate) || candidate.Equals(IPAddress.Any) || candidate.Equals(IPAddress.IPv6Any)
            || MetadataAddresses.Contains(candidate);
    }

    // libcurl uses these addresses for the HTTPS connection while retaining the original hostname for TLS.
    internal static string CurlResolveEntry(Uri repository, IEnumerable<IPAddress> addresses) =>
        $"{repository.IdnHost}:{repository.Port}:{string.Join(',', addresses.Select(address =>
            address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString()))}";

    // The whole 127/8 block is loopback, not only the conventional 127.0.0.1.
    private static bool IsLoopback(IPAddress address)
        => address.AddressFamily == AddressFamily.InterNetwork
            ? address.GetAddressBytes()[0] == 127
            : address.Equals(IPAddress.IPv6Loopback);

    private static bool IsLinkLocal(IPAddress address)
        => address.AddressFamily == AddressFamily.InterNetworkV6
            ? address.IsIPv6LinkLocal
            : address.GetAddressBytes() is [169, 254, _, _];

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
            // Windows keeps git's pack and index files read-only, which makes the first delete fail; clearing the attribute lets it succeed.
            try
            {
                ClearReadOnlyAttributes(directory);
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception retry) when (retry is IOException or UnauthorizedAccessException)
            {
                Log.Warning("Could not remove temporary Git repository ({ErrorType})", retry.GetType().Name);
            }
        }
    }

    private static void ClearReadOnlyAttributes(string directory)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(directory)) return;

        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task<(int ExitCode, string Output)> RunAsync(
        string directory, string[] arguments, string authorizationHeader, CancellationToken ct, bool allowFailure = false,
        bool useProxy = true, string resolve = null)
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
            var inheritedVariables = useProxy ? PreservedEnvironmentVariables.Concat(ProxyEnvironmentVariables) : PreservedEnvironmentVariables;
            foreach (var variable in inheritedVariables)
            {
                var value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrEmpty(value)) start.Environment[variable] = value;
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
            if (!useProxy) config.Add(("http.proxy", ""));
            if (resolve != null) config.Add(("http.curloptResolve", resolve));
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
