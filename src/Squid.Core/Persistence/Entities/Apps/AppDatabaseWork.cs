namespace Squid.Core.Persistence.Entities.Apps;

/// <summary>One backup, restore or deletion of a database Squid made for an app.</summary>
public class AppDatabaseWork : IEntity<int>
{
    public int Id { get; set; }

    /// <summary>The <see cref="ServerVolume"/> with the database's files.</summary>
    public int VolumeId { get; set; }

    /// <summary>One of <see cref="AppDatabaseWorkKinds"/>.</summary>
    public string Kind { get; set; }

    /// <summary>The backup it writes. A restore first writes what is there; null when that could not be read, and for a deletion.</summary>
    public string File { get; set; }

    /// <summary>The backup a restore puts back.</summary>
    public string FromFile { get; set; }

    /// <summary>Whether <see cref="File"/> is on the server, as the server said it last.</summary>
    public bool IsOnServer { get; set; }

    /// <summary>Of a backup.</summary>
    public long? SizeBytes { get; set; }

    public bool IsMuchSmaller { get; set; }

    /// <summary>Why it did not work; null while it is open and when it went well.</summary>
    public string Code { get; set; }

    public string Detail { get; set; }

    /// <summary>The person; null when it is the one of the day.</summary>
    public int? AskedBy { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    /// <summary>When a server of Squid took it. Only one ever does.</summary>
    public DateTimeOffset? StartedDate { get; set; }

    public DateTimeOffset? EndedDate { get; set; }
}

public static class AppDatabaseWorkKinds
{
    public const string Backup = "backup";

    public const string Restore = "restore";

    /// <summary>One that went well takes the database and all that is known of it along.</summary>
    public const string Delete = "delete";
}
