namespace Squid.Message.Enums.Plans;

/// <summary>How much of what an operation would do its preview checked.</summary>
public enum PreviewCompleteness
{
    /// <summary>The checks the pipeline runs before the handler (space, authorization, validation, the AI-agent gate) and the diff; the handler's own checks did not run.</summary>
    Generic = 1,

    /// <summary>Also the operation's own read-only checks (a deployment's lifecycle, targets and steps; a variable set's scope references), by its previewer.</summary>
    Rich = 2
}
