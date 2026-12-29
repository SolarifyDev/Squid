namespace Squid.Message.Models.Apps;

/// <summary>A database Squid made for an app, in one environment. Its backups are on the same server: they help against a mistake, not when the server is lost.</summary>
public class AppDatabaseDto
{
    public int Id { get; set; }

    public int ProjectId { get; set; }

    /// <summary>The name of the app; for a deleted one, the name it had. To delete the database, a person types it.</summary>
    public string AppName { get; set; }

    /// <summary>Such as <c>postgresql</c>.</summary>
    public string Kind { get; set; }

    /// <summary>The main version, which it keeps.</summary>
    public int? Version { get; set; }

    public int EnvironmentId { get; set; }

    public string EnvironmentName { get; set; }

    public int MachineId { get; set; }

    public string MachineName { get; set; }

    /// <summary>Squid no longer has that server, so the database can only be taken off the list.</summary>
    public bool ServerIsGone { get; set; }

    /// <summary>The Docker volume on the server that holds its files.</summary>
    public string Volume { get; set; }

    /// <summary>When the newest backup that is good was made; null when there is none.</summary>
    public DateTimeOffset? LastGoodBackup { get; set; }

    /// <summary>The hour (UTC) after which Squid makes the backup of the day.</summary>
    public int BackupHour { get; set; }

    /// <summary>The newest first: every one whose backup is still on the server, and what else was done last.</summary>
    public List<AppDatabaseWorkDto> Work { get; set; } = [];
}

/// <summary>One backup, restore or deletion.</summary>
public class AppDatabaseWorkDto
{
    /// <summary>A backup is restored by this number.</summary>
    public int Id { get; set; }

    /// <summary><c>backup</c>, <c>restore</c> or <c>delete</c>.</summary>
    public string Kind { get; set; }

    /// <summary><c>working</c>, <c>done</c> or <c>failed</c>.</summary>
    public string State { get; set; }

    /// <summary>Why it failed: one of <see cref="AppDatabaseProblems"/>.</summary>
    public string Code { get; set; }

    /// <summary>The same in words, with what to do next.</summary>
    public string Message { get; set; }

    /// <summary>There is a backup of it on the server that can be restored. A restore has one too: of what was there before it.</summary>
    public bool CanBeRestored { get; set; }

    public long? SizeBytes { get; set; }

    /// <summary>Less than half of the backup before it: somebody may have emptied a table.</summary>
    public bool IsMuchSmaller { get; set; }

    /// <summary>For a restore: the number of the backup it put back; null when that is no longer known.</summary>
    public int? FromId { get; set; }

    /// <summary>The name of the person; null for the backup Squid makes every day.</summary>
    public string AskedBy { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset? EndedDate { get; set; }
}

public static class AppDatabaseWorkStates
{
    public const string Working = "working";
    public const string Done = "done";
    public const string Failed = "failed";
}
