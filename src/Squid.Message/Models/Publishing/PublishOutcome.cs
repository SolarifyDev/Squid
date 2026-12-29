using System.Text.Json.Serialization;

namespace Squid.Message.Models.Publishing;

/// <summary>What publishing an app came to on one target, as the recipe's script reported it: where the app answers, or why it failed.</summary>
public class PublishOutcome
{
    public int MachineId { get; set; }

    /// <summary>The port on the target the app answers on; null when it failed.</summary>
    public int? Port { get; set; }

    /// <summary>The target's own address as it sees it, often one only its network can reach; null when it could not tell.</summary>
    public string Host { get; set; }

    /// <summary>One of <see cref="PublishFailureCodes"/>; null when it succeeded.</summary>
    public string FailureCode { get; set; }

    /// <summary>The fact behind the code, where it has one: the port the app does listen on, the status it answered, the exit code, the port that was taken, what the target has too little of, the minutes a build may take.</summary>
    public string FailureDetail { get; set; }

    /// <summary>With <see cref="PublishFailureCodes.PortMismatch"/>: the port it names is the only one the app can be reached on from outside its container. False also when the script does not say.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsOnlyPort { get; set; }
}

/// <summary>The closed set of reasons a recipe's script can give for a failed publish. A code it does not know is recorded as <see cref="Unknown"/>.</summary>
public static class PublishFailureCodes
{
    public const string NoDocker = "no_docker";
    public const string DockerUnreachable = "docker_unreachable";
    public const string BuildFailed = "build_failed";
    public const string ExitedAtStart = "exited_at_start";
    public const string RestartLoop = "restart_loop";
    public const string OutOfMemory = "out_of_memory";
    public const string PortMismatch = "port_mismatch";
    public const string LocalhostOnly = "localhost_only";
    public const string ErrorStatus = "error_status";
    public const string NoAnswer = "no_answer";
    public const string PortTaken = "port_taken";

    /// <summary>Too little is free on the target to build the app; the detail is one of <see cref="PublishShortages"/>. Whatever ran before still runs.</summary>
    public const string ServerTooSmall = "server_too_small";

    /// <summary>The build was given up because it took longer than its limit; the detail is the limit in minutes. Whatever ran before still runs.</summary>
    public const string BuildTooLong = "build_too_long";

    /// <summary>The package has scripts that are not to be run, and the agent on the target is too old to leave them out: nothing was unpacked, and whatever ran before still runs.</summary>
    public const string AgentTooOld = "agent_too_old";

    /// <summary>The folder to keep cannot be; the detail is one of <see cref="KeepFolderProblems"/>. Whatever ran before still runs.</summary>
    public const string KeepFolderUnusable = "keep_folder_unusable";

    /// <summary>There are kept files on the target, and it cannot be told whether they are the right ones. Nothing was changed.</summary>
    public const string KeptFilesUnclear = "kept_files_unclear";

    /// <summary>Squid kept files for the app on the target, and they are not there any more. Nothing was changed; a person has to say that they are lost before the app starts without them.</summary>
    public const string KeptFilesGone = "kept_files_gone";

    /// <summary>Squid kept files for the app on another server, and none on the target. Nothing was changed; the app stays on that server, or a person has to say that the files are not needed.</summary>
    public const string KeptFilesElsewhere = "kept_files_elsewhere";

    /// <summary>The kept folder is larger than what is copied while an app is offline; the detail is the limit in megabytes. Nothing was changed.</summary>
    public const string KeptFilesTooLarge = "kept_files_too_large";

    /// <summary>Squid made a database for the app on the target, and it is not there any more. Nothing was changed; a person has to say that it is lost before the app gets an empty one.</summary>
    public const string DatabaseFilesGone = "database_files_gone";

    /// <summary>Squid made a database for the app on another server. Nothing was changed; the app stays on that server, or a person has to say that the data is not needed.</summary>
    public const string DatabaseElsewhere = "database_elsewhere";

    /// <summary>The app's database did not start in time. Whatever ran before still runs, and none of the data was removed.</summary>
    public const string DatabaseNotReady = "database_not_ready";

    /// <summary>The app's database does not accept the password Squid has for it. Whatever ran before still runs.</summary>
    public const string DatabasePasswordWrong = "database_password_wrong";

    public const string Unknown = "unknown";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { NoDocker, DockerUnreachable, BuildFailed, ExitedAtStart, RestartLoop, OutOfMemory, PortMismatch, LocalhostOnly, ErrorStatus, NoAnswer, PortTaken, ServerTooSmall, BuildTooLong, AgentTooOld, KeepFolderUnusable, KeptFilesUnclear, KeptFilesGone, KeptFilesElsewhere, KeptFilesTooLarge, DatabaseFilesGone, DatabaseElsewhere, DatabaseNotReady, DatabasePasswordWrong, Unknown };
}

/// <summary>What <see cref="PublishFailureCodes.ServerTooSmall"/> is about: the only words a script can give as its detail.</summary>
public static class PublishShortages
{
    public const string Memory = "memory";
    public const string Disk = "disk";
}

/// <summary>What <see cref="PublishFailureCodes.KeepFolderUnusable"/> is about: the only words a script can give as its detail.</summary>
public static class KeepFolderProblems
{
    /// <summary>The app runs as a user who may not write there.</summary>
    public const string NotWritable = "not_writable";

    /// <summary>The program itself is there, so its old files would hide every new version.</summary>
    public const string HoldsProgram = "holds_program";

    /// <summary>The Dockerfile makes a volume of a folder inside it, whose files would be left behind.</summary>
    public const string VolumeInside = "volume_inside";
}
