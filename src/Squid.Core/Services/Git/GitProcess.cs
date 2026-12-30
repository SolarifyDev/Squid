using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Squid.Core.Services.Git.Exceptions;
using Squid.Message.Enums;

namespace Squid.Core.Services.Git;

/// <summary>How one Git command connects and where it is stopped.</summary>
internal sealed record GitProcessOptions(TimeSpan Timeout)
{
    public string AuthorizationHeader { get; init; }

    public bool UseProxy { get; init; }

    /// <summary>False for local-only commands against an already fetched bare repository: disables network protocols and promisor lazy fetches.</summary>
    public bool AllowNetwork { get; init; } = true;

    /// <summary>curl's host:port:address entry: the connection goes to the addresses that were checked, not to what the name resolves to a moment later.</summary>
    public string Resolve { get; init; }

    // For local -z path listings only. Retain at most one bounded record instead of the entire listing.
    public Func<string, bool> MatchPath { get; init; }

    public long MaxOutputBytes { get; init; } = 1024 * 1024;

    /// <summary>The working directory may not grow past this while the command runs.</summary>
    public long MaxDirectoryBytes { get; init; } = long.MaxValue;
}

internal sealed record GitProcessResult(int ExitCode, string Output, string Error);

/// <summary>
/// Runs Git with nothing inherited from the server: no config files, credential helpers, prompts or hooks, HTTPS only, no redirects. A command that runs too
/// long, prints too much or downloads too much is killed with its children, and one that needs too much memory is refused it.
/// </summary>
internal static class GitProcess
{
    private const int MaxErrorBytes = 16 * 1024;
    private const int MaxMemoryMegabytes = 1024;
    private const int CommandNotFound = 127;

    // The limit holds for Git and each of its children: a hostile server can make them allocate without printing or storing anything.
    private static readonly string LimitedGit = $"ulimit -d {MaxMemoryMegabytes * 1024} 2>/dev/null; exec git \"$@\"";

    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DirectoryCheckInterval = TimeSpan.FromMilliseconds(200);

    private static readonly string[] PreservedVariables = ["PATH", "SystemRoot", "TMPDIR", "TEMP", "TMP", "SSL_CERT_FILE", "SSL_CERT_DIR", "GIT_SSL_CAINFO", "GIT_SSL_CAPATH"];
    private static readonly string[] ProxyVariables = ["HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy", "NO_PROXY", "no_proxy"];

    public static async Task<GitProcessResult> RunAsync(string directory, IReadOnlyList<string> arguments, GitProcessOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var process = Start(directory, arguments, options);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        stop.CancelAfter(options.Timeout);

        var stdout = process.StandardOutput.BaseStream;
        var output = options.MatchPath == null
            ? ReadBoundedAsync(stdout, options.MaxOutputBytes, stop.Token)
            : ReadMatchingPathAsync(stdout, options.MatchPath, options.MaxOutputBytes, stop.Token);
        var error = ReadTailAsync(process.StandardError.BaseStream, MaxErrorBytes, stop.Token);
        var watch = WatchDirectoryAsync(directory, options.MaxDirectoryBytes, stop.Token);

        try
        {
            await WaitAsync(process, output, error, watch, stop.Token).ConfigureAwait(false);

            EnsureDirectoryWithin(directory, options.MaxDirectoryBytes);

            if (process.ExitCode == CommandNotFound) throw new GitSourceException(GitSourceErrorKind.GitUnavailable);

            return new GitProcessResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GitSourceException(GitSourceErrorKind.TimedOut);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await KillAsync(process).ConfigureAwait(false);
            await ObserveAsync(output, error, watch).ConfigureAwait(false);
        }
    }

    private static Process Start(string directory, IReadOnlyList<string> arguments, GitProcessOptions options)
    {
        var start = new ProcessStartInfo
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        SetCommand(start, arguments);
        IsolateEnvironment(start.Environment, directory, options);

        try
        {
            var process = Process.Start(start);

            process.StandardInput.Close();

            return process;
        }
        catch (Win32Exception)
        {
            throw new GitSourceException(GitSourceErrorKind.GitUnavailable);
        }
    }

    // The limit works on Linux, where Squid is deployed. Elsewhere only Git's own cap on a single allocation applies.
    private static void SetCommand(ProcessStartInfo start, IReadOnlyList<string> arguments)
    {
        start.FileName = OperatingSystem.IsWindows() ? "git" : "/bin/sh";

        string[] prefix = OperatingSystem.IsWindows() ? [] : ["-c", LimitedGit, "git"];

        foreach (var argument in prefix.Concat(arguments)) start.ArgumentList.Add(argument);
    }

    private static void IsolateEnvironment(IDictionary<string, string> environment, string directory, GitProcessOptions options)
    {
        var kept = (options.UseProxy ? PreservedVariables.Concat(ProxyVariables) : PreservedVariables)
            .Where(environment.ContainsKey).ToDictionary(name => name, name => environment[name]);

        environment.Clear();

        foreach (var (name, value) in kept) environment[name] = value;

        var nothing = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

        // Without a home, curl looks up the account's own and would use its .netrc.
        environment["HOME"] = directory;
        environment["GIT_ALLOC_LIMIT"] = $"{MaxMemoryMegabytes}m";
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_SYSTEM"] = nothing;
        environment["GIT_CONFIG_GLOBAL"] = nothing;
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GCM_INTERACTIVE"] = "Never";
        environment["GIT_ALLOW_PROTOCOL"] = options.AllowNetwork ? "https" : "";
        environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        if (!options.AllowNetwork) environment["GIT_NO_LAZY_FETCH"] = "1";
        environment["LC_ALL"] = "C";
        environment["TZ"] = "UTC";   // a zip holds local times, and the same commit must give the same zip on every server

        SetConfiguration(environment, ConfigurationOf(options));
    }

    private static List<(string Key, string Value)> ConfigurationOf(GitProcessOptions options)
    {
        var configuration = new List<(string Key, string Value)>
        {
            ("credential.helper", ""),
            ("protocol.allow", "never"),
            ("http.followRedirects", "false"),
            ("core.hooksPath", OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            ("maintenance.auto", "false"),
            ("gc.auto", "0")
        };

        if (options.AllowNetwork) configuration.Add(("protocol.https.allow", "always"));

        if (options.AuthorizationHeader != null) configuration.Add(("http.extraHeader", options.AuthorizationHeader));
        if (!options.UseProxy) configuration.Add(("http.proxy", ""));
        if (options.Resolve != null) configuration.Add(("http.curloptResolve", options.Resolve));

        return configuration;
    }

    // Through the environment, not arguments: any local user can read a process's arguments, and one value is the credential.
    private static void SetConfiguration(IDictionary<string, string> environment, List<(string Key, string Value)> configuration)
    {
        environment["GIT_CONFIG_COUNT"] = configuration.Count.ToString(CultureInfo.InvariantCulture);

        for (var i = 0; i < configuration.Count; i++)
        {
            environment[$"GIT_CONFIG_KEY_{i}"] = configuration[i].Key;
            environment[$"GIT_CONFIG_VALUE_{i}"] = configuration[i].Value;
        }
    }

    // The output and the directory are watched while Git runs, so a breach ends it at once instead of after it has filled the disk or memory.
    private static async Task WaitAsync(Process process, Task output, Task error, Task watch, CancellationToken ct)
    {
        var done = Task.WhenAll(process.WaitForExitAsync(ct), output, error);
        var pending = new List<Task> { done, output, watch };

        while (!done.IsCompleted)
        {
            var next = await Task.WhenAny(pending).ConfigureAwait(false);

            await next.ConfigureAwait(false);

            pending.Remove(next);
        }

        await done.ConfigureAwait(false);
    }

    private static async Task<string> ReadBoundedAsync(Stream stream, long limit, CancellationToken ct)
    {
        using var kept = new MemoryStream();
        var buffer = new byte[16 * 1024];

        while (await stream.ReadAsync(buffer, ct).ConfigureAwait(false) is var read and > 0)
        {
            if (kept.Length + read > limit) throw new GitSourceException(GitSourceErrorKind.TooLarge);

            kept.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length);
    }

    private static async Task<string> ReadMatchingPathAsync(Stream stream, Func<string, bool> matches, long limit, CancellationToken ct)
    {
        using var path = new MemoryStream();
        var buffer = new byte[16 * 1024];

        while (await stream.ReadAsync(buffer, ct).ConfigureAwait(false) is var read and > 0)
        {
            for (var start = 0; start < read;)
            {
                ct.ThrowIfCancellationRequested();
                var end = Array.IndexOf(buffer, (byte)0, start, read - start);
                var count = (end < 0 ? read : end) - start;
                if (path.Length + count > limit) throw new GitSourceException(GitSourceErrorKind.TooLarge);
                path.Write(buffer, start, count);
                if (end < 0) break;

                var name = Encoding.UTF8.GetString(path.GetBuffer(), 0, (int)path.Length);
                if (matches(name))
                {
                    // Drain stdout so Git can finish and we can still check its exit status.
                    await stream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
                    return name;
                }

                path.SetLength(0);
                start = end + 1;
            }
        }

        if (path.Length != 0) throw new GitSourceException(GitSourceErrorKind.Failed);
        return string.Empty;
    }

    // Reads to the end so Git never blocks on a full pipe, and keeps the last part: the fatal line comes last, after whatever the remote chose to print.
    private static async Task<string> ReadTailAsync(Stream stream, int limit, CancellationToken ct)
    {
        var kept = new List<byte>();
        var buffer = new byte[4 * 1024];

        while (await stream.ReadAsync(buffer, ct).ConfigureAwait(false) is var read and > 0)
        {
            kept.AddRange(buffer.AsSpan(0, read));

            if (kept.Count > limit) kept.RemoveRange(0, kept.Count - limit);
        }

        return Encoding.UTF8.GetString(kept.ToArray());
    }

    private static async Task WatchDirectoryAsync(string directory, long limit, CancellationToken ct)
    {
        if (limit == long.MaxValue) return;

        while (true)
        {
            await Task.Delay(DirectoryCheckInterval, ct).ConfigureAwait(false);

            EnsureDirectoryWithin(directory, limit);
        }
    }

    private static void EnsureDirectoryWithin(string directory, long limit)
    {
        if (limit != long.MaxValue && SizeOf(directory) > limit)
            throw new GitSourceException(GitSourceErrorKind.TooLarge);
    }

    internal static long SizeOf(string directory)
    {
        var total = 0L;

        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            // Git renames and removes its temporary files while this runs.
            try { total += file.Length; }
            catch (IOException) { }
        }

        return total;
    }

    // Best effort: failing to clean up must not replace the result or the error the caller is waiting for.
    private static async Task KillAsync(Process process)
    {
        try
        {
            if (process.HasExited) return;

            process.Kill(entireProcessTree: true);

            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(CleanupTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning("Could not stop a Git process ({ErrorType})", ex.GetType().Name);
        }
    }

    private static async Task ObserveAsync(params Task[] tasks)
    {
        try { await Task.WhenAll(tasks).WaitAsync(CleanupTimeout).ConfigureAwait(false); }
        catch (Exception) { /* each was already reported, or was cancelled above */ }
    }
}
