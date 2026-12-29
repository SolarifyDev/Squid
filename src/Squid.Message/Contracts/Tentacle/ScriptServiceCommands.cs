using System.Diagnostics;
using Halibut;
using Newtonsoft.Json;

namespace Squid.Message.Contracts.Tentacle;

public class StartScriptCommand
{
    [JsonConstructor]
    public StartScriptCommand(
        ScriptTicket scriptTicket,
        string scriptBody,
        ScriptIsolationLevel isolation,
        TimeSpan scriptIsolationMutexTimeout,
        string? isolationMutexName,
        string[] arguments,
        string? taskId,
        TimeSpan durationToWaitForScriptToFinish)
    {
        ScriptTicket = scriptTicket ?? throw new ArgumentNullException(nameof(scriptTicket));
        Arguments = arguments ?? Array.Empty<string>();
        TaskId = taskId;
        ScriptBody = scriptBody;
        Isolation = isolation;
        ScriptIsolationMutexTimeout = scriptIsolationMutexTimeout;
        IsolationMutexName = isolationMutexName;
        DurationToWaitForScriptToFinish = durationToWaitForScriptToFinish;
    }

    public StartScriptCommand(
        ScriptTicket scriptTicket,
        string scriptBody,
        ScriptIsolationLevel isolation,
        TimeSpan scriptIsolationMutexTimeout,
        string? isolationMutexName,
        string[] arguments,
        string? taskId,
        TimeSpan durationToWaitForScriptToFinish,
        params ScriptFile[] additionalFiles)
        : this(
            scriptTicket,
            scriptBody,
            isolation,
            scriptIsolationMutexTimeout,
            isolationMutexName,
            arguments,
            taskId,
            durationToWaitForScriptToFinish)
    {
        if (additionalFiles != null)
            Files.AddRange(additionalFiles);
    }

    public StartScriptCommand(
        ScriptTicket scriptTicket,
        string scriptBody,
        ScriptIsolationLevel isolation,
        TimeSpan scriptIsolationMutexTimeout,
        string? isolationMutexName,
        string[] arguments,
        string? taskId,
        TimeSpan durationToWaitForScriptToFinish,
        Dictionary<ScriptType, string> additionalScripts,
        params ScriptFile[] additionalFiles)
        : this(
            scriptTicket,
            scriptBody,
            isolation,
            scriptIsolationMutexTimeout,
            isolationMutexName,
            arguments,
            taskId,
            durationToWaitForScriptToFinish,
            additionalFiles)
    {
        if (additionalScripts == null || !additionalScripts.Any())
            return;

        foreach (var additionalScript in additionalScripts)
        {
            Scripts.Add(additionalScript.Key, additionalScript.Value);
        }
    }

    public ScriptTicket ScriptTicket { get; }

    public string ScriptBody { get; }

    public ScriptIsolationLevel Isolation { get; }

    public Dictionary<ScriptType, string> Scripts { get; } = new Dictionary<ScriptType, string>();

    public List<ScriptFile> Files { get; } = new List<ScriptFile>();

    public string[] Arguments { get; }

    public string? TaskId { get; }

    public TimeSpan ScriptIsolationMutexTimeout { get; }
    public string? IsolationMutexName { get; }

    public TimeSpan DurationToWaitForScriptToFinish { get; }

    public ScriptType ScriptSyntax { get; init; } = ScriptType.Bash;
    public string? TargetNamespace { get; init; }

    public bool LegacyDispatchOnly { get; init; }
    public bool RequireProcessTreeStop { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
}

/// <summary>
/// Native script syntaxes the Tentacle agent can execute directly. Mirrors the
/// server-side <c>Squid.Message.Models.Deployments.Execution.ScriptSyntax</c>
/// (see <c>HalibutMachineExecutionStrategy.MapSyntax</c>) so a deployment
/// targeting a Tentacle has the same syntax options as one targeting a
/// Kubernetes API target — previously the wire enum collapsed Python / CSharp /
/// FSharp into Bash, silently downgrading the script and producing
/// <c>"import: command not found"</c>-style errors at runtime.
/// </summary>
public enum ScriptType
{
    PowerShell = 0,
    Bash = 1,
    CSharp = 2,
    FSharp = 3,
    Python = 4
}

public enum ScriptIsolationLevel
{
    NoIsolation,
    FullIsolation
}

public class ScriptTicket : IEquatable<ScriptTicket>
{
    public ScriptTicket(string taskId)
    {
        TaskId = taskId ?? throw new ArgumentNullException(nameof(taskId));
    }

    public string TaskId { get; }

    public bool Equals(ScriptTicket? other)
    {
        if (ReferenceEquals(null, other))
            return false;

        if (ReferenceEquals(this, other))
            return true;

        return string.Equals(TaskId, other.TaskId, StringComparison.OrdinalIgnoreCase);
    }

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(null, obj))
            return false;

        if (ReferenceEquals(this, obj))
            return true;

        if (obj.GetType() != GetType())
            return false;

        return Equals((ScriptTicket)obj);
    }

    public override int GetHashCode()
        => TaskId != null ? StringComparer.OrdinalIgnoreCase.GetHashCode(TaskId) : 0;

    public static bool operator ==(ScriptTicket left, ScriptTicket right)
        => Equals(left, right);

    public static bool operator !=(ScriptTicket left, ScriptTicket right)
        => !Equals(left, right);

    public override string ToString()
        => TaskId;
}

public class ScriptFile
{
    [JsonConstructor]
    public ScriptFile(string name, DataStream contents, string? encryptionPassword)
    {
        Name = name;
        Contents = contents;
        EncryptionPassword = encryptionPassword;
    }

    public ScriptFile(string name, DataStream contents) : this(name, contents, null)
    {
    }

    public string Name { get; }

    public DataStream Contents { get; }

    public string? EncryptionPassword { get; }
}

public class ScriptStatusRequest
{
    public ScriptStatusRequest(ScriptTicket ticket, long lastLogSequence)
    {
        Ticket = ticket;
        LastLogSequence = lastLogSequence;
    }

    public ScriptTicket Ticket { get; }

    public long LastLogSequence { get; }
}

public class ScriptStatusResponse
{
    public ScriptStatusResponse(
        ScriptTicket ticket,
        ProcessState state,
        int exitCode,
        List<ProcessOutput> logs,
        long nextLogSequence)
    {
        Ticket = ticket;
        State = state;
        ExitCode = exitCode;
        Logs = logs;
        NextLogSequence = nextLogSequence;
    }

    public ScriptTicket Ticket { get; }

    public List<ProcessOutput> Logs { get; }

    public long NextLogSequence { get; }

    public ProcessState State { get; }

    public int ExitCode { get; }

    /// <summary>The agent verified the script is stopped and fenced future starts of this ticket.</summary>
    public bool StopConfirmed { get; set; }

    /// <summary>The stop was confirmed for a ticket this agent had accepted before cancellation.</summary>
    public bool KnownTicketStopConfirmed { get; set; }

    /// <summary>Cancel durably fenced a ticket for which this agent found no launch. Valid only at the dispatch endpoint.</summary>
    public string StartFenceEpoch { get; set; }
}

[DebuggerDisplay("{Occurred} | {Source} | {Text}")]
public class ProcessOutput
{
    public ProcessOutput(ProcessOutputSource source, string text) : this(source, text, DateTimeOffset.UtcNow)
    {
    }

    [JsonConstructor]
    public ProcessOutput(ProcessOutputSource source, string text, DateTimeOffset occurred)
    {
        Source = source;
        Text = text;
        Occurred = occurred;
    }

    public ProcessOutputSource Source { get; }

    public DateTimeOffset Occurred { get; }

    public string Text { get; }
}

public enum ProcessOutputSource
{
    StdOut,
    StdErr,
    Debug
}

public enum ProcessState
{
    Pending,
    Running,
    Complete
}

public class UploadResult
{
    public UploadResult(string fullPath, string hash, long length)
    {
        FullPath = fullPath;
        Hash = hash;
        Length = length;
    }

    public string FullPath { get; }

    public string Hash { get; }

    public long Length { get; }
}

public class CompleteScriptCommand
{
    public CompleteScriptCommand(ScriptTicket ticket, long lastLogSequence)
    {
        Ticket = ticket;
        LastLogSequence = lastLogSequence;
    }

    public ScriptTicket Ticket { get; }

    public long LastLogSequence { get; }
}

public class CancelScriptCommand
{
    public CancelScriptCommand(ScriptTicket ticket, long lastLogSequence)
    {
        Ticket = ticket;
        LastLogSequence = lastLogSequence;
    }

    public ScriptTicket Ticket { get; }

    public long LastLogSequence { get; }
}
