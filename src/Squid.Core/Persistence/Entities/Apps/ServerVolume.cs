namespace Squid.Core.Persistence.Entities.Apps;

/// <summary>A Docker volume with data of an app, as the script on the server reported it last, or as it is about to make it.</summary>
public class ServerVolume : IEntity<int>
{
    public int Id { get; set; }

    public int SpaceId { get; set; }

    public string Volume { get; set; }

    /// <summary>One of <see cref="ServerVolumeKinds"/>.</summary>
    public string Kind { get; set; }

    /// <summary>For kept files: the folder in the app's container.</summary>
    public string Folder { get; set; }

    /// <summary>For a database: its main version, which alone can read the files.</summary>
    public int? Version { get; set; }

    /// <summary>The server reported it. Before that it is only known that a run may make it there.</summary>
    public bool IsMade { get; set; } = true;

    // No foreign keys: the data is still there when they are deleted.
    public int MachineId { get; set; }
    public int ProjectId { get; set; }
    public int EnvironmentId { get; set; }
    public string MachineName { get; set; }
    public string AppName { get; set; }
    public string EnvironmentName { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
}

public static class ServerVolumeKinds
{
    public const string Files = "files";

    public const string Database = "database";
}
