using System.Collections.Concurrent;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Core.Services.Messaging;

/// <summary>
/// What a Mediator message declares about itself for callers: its public summary (<see cref="MessageSummaryAttribute"/>) and, for a command,
/// its change-risk tier (<see cref="ChangeRiskAttribute"/>). The one source the OpenAPI document and any other description of the API read.
/// Read once per message type.
/// </summary>
public static class MessageMetadata
{
    private sealed record Declared(string Summary, ChangeRisk? Risk);

    private static readonly ConcurrentDictionary<Type, Declared> Cache = new();

    /// <summary>The message's public summary; null when it declares none.</summary>
    public static string SummaryOf(Type messageType) => DeclaredOn(messageType).Summary;

    /// <summary>The command's change-risk tier; null for a request, or a command that declares none.</summary>
    public static ChangeRisk? RiskOf(Type messageType) => DeclaredOn(messageType).Risk;

    private static Declared DeclaredOn(Type messageType) => Cache.GetOrAdd(messageType, Read);

    private static Declared Read(Type messageType) => new(messageType.GetCustomAttribute<MessageSummaryAttribute>()?.Summary, messageType.GetCustomAttribute<ChangeRiskAttribute>()?.Risk);
}
