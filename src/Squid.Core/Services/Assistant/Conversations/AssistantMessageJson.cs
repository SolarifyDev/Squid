using System.Text.Json;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Conversations;

/// <summary>A model message as saved in <c>assistant_message.content_json</c> and as a person reads it.</summary>
public static class AssistantMessageJson
{
    public static string Serialize(ModelMessage message) => JsonSerializer.Serialize(message);

    public static ModelMessage Deserialize(string json) => JsonSerializer.Deserialize<ModelMessage>(json);

    public static string RoleOf(ModelMessage message) => message.Role switch
    {
        ModelRole.User => "user",
        ModelRole.Assistant => "assistant",
        _ => "tool"
    };

    public static AssistantMessageDto ToDto(int seq, ModelMessage message, DateTimeOffset createdDate) => new()
    {
        Seq = seq,
        Role = RoleOf(message),
        Text = message.Text,
        ToolCalls = message.ToolCalls.Select(c => new AssistantToolCallDto { Id = c.Id, Name = c.Name, ArgumentsJson = c.ArgumentsJson }).ToList(),
        ToolCallId = message.ToolCallId,
        IsError = message.IsError,
        CreatedDate = createdDate
    };
}
