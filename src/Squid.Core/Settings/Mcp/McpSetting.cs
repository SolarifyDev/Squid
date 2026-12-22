namespace Squid.Core.Settings.Mcp;

/// <summary>Tunables of the MCP endpoint. Code defaults only.</summary>
public class McpSetting : IConfigurationSetting
{
    public const int DefaultMaxResultChars = 60_000;

    public const int DefaultSearchLimit = 20;

    public const int DefaultLogTailLines = 200;

    public const int DefaultStepTypeLimit = 100;

    /// <summary>The longest tool result, in characters of its JSON, returned whole; a longer one is cut there and marked truncated.</summary>
    public int MaxResultChars { get; set; } = DefaultMaxResultChars;

    /// <summary>How many operations <c>squid_search_operations</c> returns when the call does not say.</summary>
    public int SearchLimit { get; set; } = DefaultSearchLimit;

    /// <summary>How many log lines <c>squid_get_task_log</c>, and <c>squid_wait_task</c> for new lines, return when the call does not say.</summary>
    public int LogTailLines { get; set; } = DefaultLogTailLines;

    /// <summary>How many step types <c>squid_list_step_types</c> returns when the call does not say: enough for the whole catalog in one call.</summary>
    public int StepTypeLimit { get; set; } = DefaultStepTypeLimit;
}
