namespace Squid.Message.Models.Git;

/// <summary>
/// One commit of a repository. <c>Url</c> is the address that answered (a pasted GitLab address gains its <c>.git</c>). <c>Reference</c> is the branch or tag
/// the commit was found by, or the commit itself.
/// </summary>
public sealed record GitRevision(string Url, string Reference, string Commit);

/// <summary>
/// The files of a revision, or of one folder of it, as one zip. Submodule contents and LFS files are not in it; the flags say when there are any. <c>LeftOut</c>
/// names the files that look like secrets and are not in it either; <c>LinksLeftOut</c> the symbolic links that lead out of the folder, which are not in it because nothing they lead to is.
/// </summary>
public sealed record GitSnapshot(GitRevision Revision, int FileCount, long ContentBytes, bool HasSubmodules, bool UsesLfs, IReadOnlyList<string> LeftOut, IReadOnlyList<string> LinksLeftOut);
