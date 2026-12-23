using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Api.Mcp;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>What a person's page is told when a tool call starts: the call, and the task it waits for, so that the page can follow that task live itself (as the person, not through the model).</summary>
public static class AssistantToolEvents
{
    private const string TaskIdArgument = "taskId";

    public static JsonObject Started(ModelToolCall call)
    {
        var started = new JsonObject { ["id"] = call.Id, ["name"] = call.Name };

        if (call.Name == McpTools.WaitTask && TaskIdOf(call.ArgumentsJson) is { } taskId) started[TaskIdArgument] = taskId;

        return started;
    }

    // The model wrote the arguments: whatever is not a task id is left for the call itself to refuse.
    private static int? TaskIdOf(string argumentsJson)
    {
        try
        {
            using var arguments = JsonDocument.Parse(argumentsJson ?? string.Empty);

            return arguments.RootElement.ValueKind == JsonValueKind.Object && arguments.RootElement.TryGetProperty(TaskIdArgument, out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var taskId) ? taskId : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
