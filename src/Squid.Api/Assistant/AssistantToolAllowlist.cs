using Squid.Api.Mcp;

namespace Squid.Api.Assistant;

/// <summary>
/// The tools the assistant may run: those whose annotations say read-only (<see cref="McpToolAnnotations"/>, derived from the kind of call a tool
/// sends), which includes the plan previews (a dry run that writes nothing), and the apply of a plan, the one way it changes anything. That apply
/// is not free: it needs a person's approval every time and only for what <c>IAssistantWritePolicy</c> lists. Every direct change stays out. A new
/// tool is in or out by what it sends; the apply is the one named exception.
/// </summary>
public static class AssistantToolAllowlist
{
    public static bool Allows(McpToolDefinition tool) => McpToolAnnotations.Of(tool).ReadOnlyHint == true || tool.Name == McpTools.ApplyPlan;

    public static IReadOnlyList<string> Names(IEnumerable<McpToolDefinition> tools) => tools.Where(Allows).Select(t => t.Name).ToList();
}
