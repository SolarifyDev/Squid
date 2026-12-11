using System.Text.RegularExpressions;

namespace Squid.Tentacle.ScriptExecution;

/// <summary>
/// The one definition of a valid script ticket id, shared by every place that turns a ticket into a path, a file name or a Kubernetes object name
/// (<c>LocalScriptService</c>, <c>ScriptPodService</c>, <c>ScriptTombstoneStore</c>). Alphanumerics, hyphen and underscore, 1-64 chars: a value with
/// <c>..</c>, a separator, whitespace or a NUL cannot escape the workspace. Anchored with <c>\z</c>, not <c>$</c>, which would also accept a trailing newline.
/// </summary>
internal static class TicketIdValidator
{
    public const string PatternText = "^[a-zA-Z0-9_-]{1,64}$";

    private static readonly Regex Whitelist = new(@"^[a-zA-Z0-9_-]{1,64}\z", RegexOptions.Compiled);

    public static bool IsValid(string? ticketId) => ticketId != null && Whitelist.IsMatch(ticketId);

    public static string EnsureValid(string? ticketId)
    {
        if (!IsValid(ticketId))
            throw new ArgumentException(
                $"Invalid ticketId (got: '{ticketId ?? "<null>"}'). Must match {PatternText} — " +
                "alphanumerics + hyphen + underscore, 1-64 chars. Path-traversal, whitespace, " +
                "null bytes, and non-ASCII characters are rejected to prevent workspace-dir " +
                "escape attacks.",
                nameof(ticketId));

        return ticketId!;
    }
}
