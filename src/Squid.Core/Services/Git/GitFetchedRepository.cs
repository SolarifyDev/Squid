using Squid.Core.Services.Git.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Git;

namespace Squid.Core.Services.Git;

/// <summary>
/// A revision's objects in a temporary bare repository, removed on dispose. Nothing is checked out, so no file of the repository ever runs or lands on the
/// server's disk by its own name. <see cref="RunAsync"/> reads from it with any local Git command (diff, ls-tree, cat-file, archive).
/// </summary>
public sealed class GitFetchedRepository : IDisposable
{
    private readonly GitProcessOptions _options;

    internal GitFetchedRepository(string directory, GitRevision revision, TimeSpan commandTimeout)
    {
        Directory = directory;
        Revision = revision;
        _options = new GitProcessOptions(commandTimeout) { AllowNetwork = false };
    }

    public GitRevision Revision { get; }

    internal string Directory { get; }

    /// <summary>The command's output. Output over <paramref name="maxOutputBytes"/> fails as too large; a failed command throws.</summary>
    public async Task<string> RunAsync(IReadOnlyList<string> arguments, long maxOutputBytes, CancellationToken ct)
    {
        var result = await TryRunAsync(arguments, maxOutputBytes, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            throw new GitSourceException(GitSourceErrorKind.Failed);

        return result.Output;
    }

    internal async Task<bool> HasMatchingPathAsync(string previous, string head, Func<string, bool> matches, CancellationToken ct)
    {
        var result = await GitProcess.RunAsync(Directory,
            ["diff", "--name-only", "-z", "--no-renames", previous, head, "--"], _options with { MatchPath = matches }, ct)
            .ConfigureAwait(false);
        if (result.ExitCode != 0) throw new GitSourceException(GitSourceErrorKind.Failed);
        return result.Output.Length != 0;
    }

    internal Task<GitProcessResult> TryRunAsync(IReadOnlyList<string> arguments, long maxOutputBytes, CancellationToken ct)
        => GitProcess.RunAsync(Directory, arguments, _options with { MaxOutputBytes = maxOutputBytes }, ct);

    public void Dispose() => Delete(Directory);

    internal static void Delete(string directory)
    {
        try
        {
            // Git keeps its packs read-only, which stops a delete on Windows.
            if (OperatingSystem.IsWindows()) ClearReadOnly(directory);

            System.IO.Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Could not remove a temporary Git repository ({ErrorType})", ex.GetType().Name);
        }
    }

    private static void ClearReadOnly(string directory)
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
    }
}
