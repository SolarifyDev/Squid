namespace Squid.Message.Enums;

/// <summary>Why a Git repository could not be read, so a caller can tell the person what to change.</summary>
public enum GitSourceErrorKind
{
    /// <summary>Git failed for a reason none of the others names.</summary>
    Failed = 0,

    InvalidUrl = 1,

    InvalidReference = 2,

    /// <summary>The host resolves to an address Squid does not connect to (this machine, link-local, cloud metadata).</summary>
    AddressDenied = 3,

    HostNotFound = 4,

    Unreachable = 5,

    CertificateNotTrusted = 6,

    /// <summary>No such repository, or a private one read without credentials: hosts answer both the same way.</summary>
    RepositoryNotFoundOrPrivate = 7,

    CredentialRejected = 8,

    ReferenceNotFound = 9,

    TooLarge = 10,

    TimedOut = 11,

    /// <summary>The account cannot be used for Git: another space, another type, limited to environments, or incomplete.</summary>
    AccountUnusable = 12,

    /// <summary>Git is missing on the Squid server, or too old.</summary>
    GitUnavailable = 13,

    /// <summary>The host answers with a redirect; Squid does not follow one, since it could carry the credential elsewhere.</summary>
    Redirected = 14,

    /// <summary>Only public hosts may be read here, and this one has no public address. Said of an unknown name too, so that nobody learns which names exist inside the network.</summary>
    HostNotPublic = 15,

    FolderNotFound = 16,

    CredentialOriginDenied = 17
}
