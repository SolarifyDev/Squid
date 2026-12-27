using Squid.Core.Services.Git.Exceptions;
using Squid.Message.Enums;

namespace Squid.Core.Services.Git;

/// <summary>A folder of a repository; the whole repository when <paramref name="Folder"/> is null.</summary>
public sealed record GitLocation(GitSource Source, string Folder = null);

public interface IGitSourceLocator : IScopedDependency
{
    /// <summary>Finds what a pasted address means: the repository, the branch, tag or commit, and the folder. The reference comes from the address; how to connect comes from <paramref name="pasted"/>.</summary>
    Task<GitLocation> LocateAsync(GitSource pasted, CancellationToken ct);
}

public sealed class GitSourceLocator(IGitRemoteReader reader) : IGitSourceLocator
{
    // Each part is one question to the host, and an address can have a thousand.
    private const int MaxReferenceParts = 8;

    public async Task<GitLocation> LocateAsync(GitSource pasted, CancellationToken ct)
    {
        if (!GitAddress.TryRead(pasted.Url, out var address))
            throw new GitSourceException(GitSourceErrorKind.InvalidUrl);

        var source = pasted with { Url = address.Url, Reference = null };

        if (address.Path == null) return new GitLocation(source);

        return await SplitAsync(source, address.Path.Split('/'), ct).ConfigureAwait(false);
    }

    // The shortest name that exists is the one: Git does not let "feature" and "feature/one" both be branches.
    private async Task<GitLocation> SplitAsync(GitSource source, string[] parts, CancellationToken ct)
    {
        for (var length = 1; length <= Math.Min(parts.Length, MaxReferenceParts); length++)
        {
            var candidate = source with { Reference = string.Join('/', parts.Take(length)) };

            if (await ExistsAsync(candidate, ct).ConfigureAwait(false)) return new GitLocation(candidate, FolderOf(parts.Skip(length)));
        }

        throw new GitSourceException(GitSourceErrorKind.ReferenceNotFound);
    }

    private async Task<bool> ExistsAsync(GitSource candidate, CancellationToken ct)
    {
        try
        {
            await reader.ResolveAsync(candidate, ct).ConfigureAwait(false);

            return true;
        }
        // Not every folder could be part of a branch's name (".github"), and a name that cannot exist does not exist.
        catch (GitSourceException ex) when (ex.Kind is GitSourceErrorKind.ReferenceNotFound or GitSourceErrorKind.InvalidReference)
        {
            return false;
        }
    }

    private static string FolderOf(IEnumerable<string> parts)
    {
        var folder = string.Join('/', parts);

        return folder.Length == 0 ? null : folder;
    }
}
