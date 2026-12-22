namespace Squid.Message.Models.Git;

/// <summary>
/// One commit of a repository. <c>Url</c> is the address that answered (a pasted GitLab address gains its <c>.git</c>). <c>Reference</c> is the branch or tag
/// the commit was found by, or the commit itself.
/// </summary>
public sealed record GitRevision(string Url, string Reference, string Commit);

/// <summary>A revision's files as one zip. Submodule contents and LFS files are not in it; the flags say when the repository has them.</summary>
public sealed record GitSnapshot(GitRevision Revision, int FileCount, long ContentBytes, bool HasSubmodules, bool UsesLfs);
