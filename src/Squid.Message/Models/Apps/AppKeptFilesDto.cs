namespace Squid.Message.Models.Apps;

/// <summary>Files of an app that Squid kept on a server, as its last deployment there reported them.</summary>
public class AppKeptFilesDto
{
    public int Id { get; set; }

    public int MachineId { get; set; }

    /// <summary>What the server was called when its last deployment ran: it may be deleted in Squid, and the files are still on it.</summary>
    public string MachineName { get; set; }

    public int EnvironmentId { get; set; }

    /// <summary>The folder in the app's container.</summary>
    public string Folder { get; set; }

    /// <summary>The Docker volume on the server that holds them.</summary>
    public string Volume { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
}
