using Squid.Core.Persistence.Entities.Apps;
using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Publishing.Databases;

/// <summary>What each of <see cref="AppDatabaseProblems"/> means for whoever looks after the app, and what to do.</summary>
public static class AppDatabaseWords
{
    public static string Of(string kind, string code, string detail) => code switch
    {
        null => null,
        AppDatabaseProblems.NoRoom => $"The disk of the server has too little room{In(detail)}. Nothing was changed, and the backups there stay. Free some space, then try again.",
        AppDatabaseProblems.BackupFailed when IsRestore(kind) => "What the database holds now could not be backed up first, and what was there before the last restore would have been lost. Nothing was changed.",
        AppDatabaseProblems.BackupFailed => "The backup could not be written completely, so it does not count. The ones before it stay. Look at the disk of the server and at the logs of the database, then try again.",
        AppDatabaseProblems.BackupGone => "This backup is not on the server any more. Nothing was changed. Choose another one.",
        AppDatabaseProblems.DatabaseNotThere => "The database is not on the server any more, or it does not say that it is this app's. Publish the app again to see what is missing.",
        AppDatabaseProblems.DatabaseNotRunning => "The database does not run. Look at its logs on the server and start it, or publish the app again.",
        AppDatabaseProblems.RestoreFailed => "The backup could not be put in place. The app has the data it had before.",
        AppDatabaseProblems.AppNotWell => "The app did not run with the restored data, so it has the data it had before again. The version that is online may need tables the backup does not have: go back to the version of that time first.",
        AppDatabaseProblems.NotGivenBack => "The app did not run with the restored data, and the data of before could not be put back. It is in the database 'app_before' beside the app's own, and in the backup made just before.",
        AppDatabaseProblems.ServerDidNotAnswer => $"The server did not say how it ended{In(detail)}. {Unknown(kind)}",
        AppDatabaseProblems.TookTooLong => $"It took too long, so Squid stopped waiting. {Unknown(kind)}",
        _ => $"Squid was stopped in between. {Unknown(kind)}"
    };

    private static bool IsRestore(string kind) => kind == AppDatabaseWorkKinds.Restore;

    private static string Unknown(string kind) => IsRestore(kind) ? "Look at the app: it has either the restored data or the data of before, never a mixture." : "The backups made before stay. Try again.";

    private static string In(string detail) => string.IsNullOrWhiteSpace(detail) ? string.Empty : $" ({detail.TrimEnd('.')})";
}
