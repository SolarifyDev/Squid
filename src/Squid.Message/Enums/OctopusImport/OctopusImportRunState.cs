namespace Squid.Message.Enums.OctopusImport;

/// <summary>Where the import of a session stands, for whoever waits for it.</summary>
public enum OctopusImportRunState
{
    /// <summary>Nothing is being imported: the import is queued, or nobody confirmed the session (again).</summary>
    NotStarted = 0,

    Running = 1,

    /// <summary>It ended, well or not: the session's state says how. A session that is Validated again imported nothing and can be imported again.</summary>
    Finished = 2
}
