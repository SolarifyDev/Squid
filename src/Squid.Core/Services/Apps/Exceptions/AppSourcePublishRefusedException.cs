namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>A commit of an app's repository was not published. The words say what has to be done, and by whom; they never name the access token or quote the host.</summary>
public sealed class AppSourcePublishRefusedException(string code, string message) : InvalidOperationException(message)
{
    /// <summary>The app was never published from a repository.</summary>
    public const string NoSource = "source_not_set";

    /// <summary>The request does not say which commit.</summary>
    public const string CommitNeeded = "source_commit_needed";

    /// <summary>The repository is at another commit than the request says.</summary>
    public const string CommitMoved = "source_commit_moved";

    /// <summary>The repository could not be read in the time a request has.</summary>
    public const string TookTooLong = "source_took_too_long";

    /// <summary>As many repositories are being read as may be.</summary>
    public const string TooManyReads = "source_too_many_reads";

    /// <summary>The field of the request that says the commit.</summary>
    public const string CommitField = "seenCommit";

    /// <summary>One of the above, or one of <c>AppSetupResultCodes</c> when a run would end with it for the same reason. Clients branch on it.</summary>
    public string Code { get; } = code;

    public string Field => Code is CommitNeeded or CommitMoved ? CommitField : null;
}
