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

    /// <summary>With <see cref="IsOnlyPort"/>: the port the app was expected on inside its container, as the script used it. Null when the script does not say, as that of an older version.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AskedPort { get; set; }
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

    public const string Unknown = "unknown";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { NoDocker, DockerUnreachable, BuildFailed, ExitedAtStart, RestartLoop, OutOfMemory, PortMismatch, LocalhostOnly, ErrorStatus, NoAnswer, PortTaken, ServerTooSmall, BuildTooLong, AgentTooOld, Unknown };
}

/// <summary>What <see cref="PublishFailureCodes.ServerTooSmall"/> is about: the only words a script can give as a detail, every other detail is a number.</summary>
public static class PublishShortages
{
    public const string Memory = "memory";
    public const string Disk = "disk";
}
