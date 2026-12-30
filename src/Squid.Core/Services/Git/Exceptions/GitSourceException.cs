using Squid.Message.Enums;

namespace Squid.Core.Services.Git.Exceptions;

/// <summary>A repository could not be read. The message is safe to show: it never holds Git's own output, which the remote partly writes.</summary>
public sealed class GitSourceException(GitSourceErrorKind kind, string host = null) : InvalidOperationException(MessageOf(kind, host))
{
    public GitSourceErrorKind Kind { get; } = kind;
    public string Host { get; } = host;

    internal static string MessageOf(GitSourceErrorKind kind, string host = null) => kind switch
    {
        GitSourceErrorKind.InvalidUrl => "The repository address must be an https:// address without a user name, password, query or fragment.",
        GitSourceErrorKind.InvalidReference => "The branch, tag or commit name is not valid.",
        GitSourceErrorKind.AddressDenied => "Squid does not connect to the address this repository host points to. An administrator can list the host in GitSource:TrustedHosts.",
        GitSourceErrorKind.HostNotFound => "The repository host could not be found. Check the address.",
        GitSourceErrorKind.Unreachable => "The repository host did not answer. If this server needs a proxy to reach it, an administrator can list the host in GitSource:TrustedHosts.",
        GitSourceErrorKind.CertificateNotTrusted => "The repository host's certificate is not trusted by the Squid server.",
        GitSourceErrorKind.RepositoryNotFoundOrPrivate => "The repository does not exist or is private. Check the address, or choose an account that can read it.",
        GitSourceErrorKind.CredentialRejected => "The repository host refused the account. Check its user name and token, and that it can read this repository.",
        GitSourceErrorKind.CredentialOriginDenied => "This account is not approved for the repository's HTTPS origin. Ask an administrator to check GitSource:CredentialOrigins.",
        GitSourceErrorKind.ReferenceNotFound => "The branch, tag or commit was not found in the repository.",
        GitSourceErrorKind.TooLarge => "The repository is larger than Squid allows.",
        GitSourceErrorKind.TimedOut => "Reading the repository took too long.",
        GitSourceErrorKind.AccountUnusable => "The account cannot be used for Git. Use a Token or a Username/Password account of this space that is not limited to environments.",
        GitSourceErrorKind.GitUnavailable => "Git is missing on the Squid server or older than 2.37.",
        GitSourceErrorKind.Redirected => "The repository host redirects this address. Use the repository's clone address.",
        GitSourceErrorKind.HostNotPublic => $"Squid found no public address for {host ?? "the repository host"}. If it is inside your network, an administrator can list it in GitSource:TrustedHosts.",
        GitSourceErrorKind.FolderNotFound => "The folder was not found in the repository.",
        _ => "The Git repository could not be read."
    };
}
