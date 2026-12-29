namespace Squid.Message.Models.Apps;

/// <summary>Why a database could not be backed up, restored or deleted. The page has words for each.</summary>
public static class AppDatabaseProblems
{
    public const string NoRoom = "no_room";
    public const string BackupFailed = "backup_failed";

    /// <summary>The file is not on the server any more.</summary>
    public const string BackupGone = "backup_gone";

    public const string DatabaseNotThere = "database_not_there";
    public const string DatabaseNotRunning = "database_not_running";

    /// <summary>A container still uses it, so it is not deleted.</summary>
    public const string DatabaseInUse = "database_in_use";

    /// <summary>The data of before is still what the app uses.</summary>
    public const string RestoreFailed = "restore_failed";

    /// <summary>The app did not run with the restored data, so it has the data of before again.</summary>
    public const string AppNotWell = "app_not_well";

    /// <summary>As the one before, only that the data of before could not be given back.</summary>
    public const string NotGivenBack = "not_given_back";

    public const string ServerDidNotAnswer = "server_did_not_answer";
    public const string TookTooLong = "took_too_long";

    /// <summary>Squid stopped in between. How it ended on the server is not known.</summary>
    public const string Interrupted = "interrupted";

    public static readonly IReadOnlyList<string> All = [NoRoom, BackupFailed, BackupGone, DatabaseNotThere, DatabaseNotRunning, DatabaseInUse, RestoreFailed, AppNotWell, NotGivenBack, ServerDidNotAnswer, TookTooLong, Interrupted];
}
