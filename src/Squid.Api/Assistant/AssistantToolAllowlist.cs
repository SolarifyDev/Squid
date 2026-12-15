using Squid.Api.Mcp;

namespace Squid.Api.Assistant;

/// <summary>
/// The tools the assistant may run in this phase: exactly those whose annotations say read-only (<see cref="McpToolAnnotations"/>, derived from
/// the kind of call a tool sends), which includes the plan previews (a dry run that writes nothing). The apply of a plan and every direct change
/// are never in it. There is no list of names to keep in step: a new tool is in or out by what it sends.
/// </summary>
public static class AssistantToolAllowlist
{
    public static bool Allows(McpToolDefinition tool) => McpToolAnnotations.Of(tool).ReadOnlyHint == true;

    public static IReadOnlyList<string> Names(IEnumerable<McpToolDefinition> tools) => tools.Where(Allows).Select(t => t.Name).ToList();
}
