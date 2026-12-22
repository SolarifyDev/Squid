using System.Text.RegularExpressions;
using Squid.Message.Enums;

namespace Squid.Core.Services.Git;

/// <summary>Reads why Git failed from its own fatal and error lines. Lines the remote sent ("remote: …") are ignored: it could write anything there.</summary>
internal static partial class GitFailure
{
    private static readonly (string Text, GitSourceErrorKind Kind)[] Known =
    [
        ("could not read Username", GitSourceErrorKind.CredentialRejected),
        ("Authentication failed", GitSourceErrorKind.CredentialRejected),
        ("returned error: 401", GitSourceErrorKind.CredentialRejected),
        ("returned error: 403", GitSourceErrorKind.CredentialRejected),
        ("returned error: 404", GitSourceErrorKind.RepositoryNotFoundOrPrivate),
        ("' not found", GitSourceErrorKind.RepositoryNotFoundOrPrivate),
        ("returned error: 30", GitSourceErrorKind.Redirected),
        ("unable to update url base from redirection", GitSourceErrorKind.Redirected),
        ("couldn't find remote ref", GitSourceErrorKind.ReferenceNotFound),
        ("not our ref", GitSourceErrorKind.ReferenceNotFound),
        ("unadvertised object", GitSourceErrorKind.ReferenceNotFound),
        ("over limit", GitSourceErrorKind.TooLarge),
        ("out of memory", GitSourceErrorKind.TooLarge),
        ("Could not resolve host", GitSourceErrorKind.HostNotFound),
        ("certificate", GitSourceErrorKind.CertificateNotTrusted),
        ("SSL_connect", GitSourceErrorKind.Unreachable),
        ("Failed to connect", GitSourceErrorKind.Unreachable),
        ("Couldn't connect", GitSourceErrorKind.Unreachable),
        ("timed out", GitSourceErrorKind.Unreachable),
        ("Connection reset", GitSourceErrorKind.Unreachable)
    ];

    public static GitSourceErrorKind KindOf(string error, bool hasCredential)
    {
        var lines = error.Split('\n').Where(IsFromGit).Select(l => QuotedUrl().Replace(l, "''")).ToList();
        var kind = Known.FirstOrDefault(k => lines.Any(l => l.Contains(k.Text, StringComparison.OrdinalIgnoreCase))).Kind;

        // Git asks for a user name whenever a host refuses what it was given, and prompts are off: with a credential that one was refused, without one the
        // repository is private or missing.
        return kind == GitSourceErrorKind.CredentialRejected && !hasCredential ? GitSourceErrorKind.RepositoryNotFoundOrPrivate : kind;
    }

    // Git repeats the address, and a repository may be called "certificate-api".
    [GeneratedRegex("'https://[^']*'")]
    private static partial Regex QuotedUrl();

    private static bool IsFromGit(string line) => line.StartsWith("fatal:", StringComparison.Ordinal) || line.StartsWith("error:", StringComparison.Ordinal);
}
