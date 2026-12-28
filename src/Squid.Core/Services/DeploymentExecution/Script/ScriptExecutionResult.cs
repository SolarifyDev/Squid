using Squid.Message.Constants;

namespace Squid.Core.Services.DeploymentExecution.Script;

public class ScriptExecutionResult
{
    public bool Success { get; set; }
    public List<string> LogLines { get; set; } = new();
    public List<string> StderrLines { get; set; } = new();
    public int ExitCode { get; set; }

    /// <summary>Whether a remote stop was confirmed when execution ended before normal completion.</summary>
    public bool? RemoteStopConfirmed { get; set; }

    /// <summary>
    /// True when output was streamed live to the task log as the script ran. The bulk
    /// post-completion persistence is then skipped to avoid duplicating those lines. Defaults to
    /// false, so any execution path that does not stream behaves exactly as before.
    /// </summary>
    public bool OutputStreamed { get; set; }

    /// <summary>Ordered, bounded suffix not acknowledged by the live sink. Null for legacy, non-streamed output.</summary>
    internal IReadOnlyList<ScriptOutputLine> UnacknowledgedOutput { get; set; }

    /// <summary>
    /// The service messages as the next step needs them. Unlike <see cref="LogLines"/> they can hold a secret in Base64, so they are read and never shown or stored. Null
    /// for output that is not masked before it is read.
    /// </summary>
    internal IReadOnlyList<string> ServiceMessages { get; set; }

    /// <summary>What output variables and outcomes are read from.</summary>
    internal IReadOnlyList<string> LinesToRead => ServiceMessages ?? LogLines;

    public string BuildErrorSummary(int maxLines = 10)
    {
        var description = ScriptExitCodes.Describe(ExitCode);
        var stderr = StderrLines.Count > 0 ? StderrLines : LogLines;
        var tail = stderr.Count > maxLines ? stderr.Skip(stderr.Count - maxLines).ToList() : stderr;
        var summary = string.Join(Environment.NewLine, tail);

        if (string.IsNullOrWhiteSpace(summary))
            return $"{description} (exit code {ExitCode})";

        return $"{description} (exit code {ExitCode}):{Environment.NewLine}{summary}";
    }
}
