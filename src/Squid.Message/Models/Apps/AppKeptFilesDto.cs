namespace Squid.Message.Models.Apps;

/// <summary>Files of an app that Squid kept on a server, as its last deployment there reported them.</summary>
public class AppKeptFilesDto
{
    public int Id { get; set; }

    public int ProjectId { get; set; }

    /// <summary>The name of the app; for a deleted one, the name it had. To delete the files, a person types it.</summary>
    public string AppName { get; set; }

    public int MachineId { get; set; }

    /// <summary>What the server was called when its last deployment ran: it may be deleted in Squid, and the files are still on it.</summary>
    public string MachineName { get; set; }

    public int EnvironmentId { get; set; }

    /// <summary>As it was when the files were kept: the environment can be gone.</summary>
    public string EnvironmentName { get; set; }

    /// <summary>The folder in the app's container.</summary>
    public string Folder { get; set; }

    /// <summary>The Docker volume on the server that holds them.</summary>
    public string Volume { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
}

/// <summary>What the server says about kept files.</summary>
public class AppKeptFilesStateDto
{
    /// <summary>False when they are not on the server any more.</summary>
    public bool Exists { get; set; }

    /// <summary>In Docker's words, such as 12.3MB; null when it did not say.</summary>
    public string Size { get; set; }

    /// <summary>The containers that have them, stopped ones too. While there are any, the files cannot be deleted.</summary>
    public List<string> UsedBy { get; set; } = [];
}
