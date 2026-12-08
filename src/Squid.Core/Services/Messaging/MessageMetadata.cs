using System.Collections.Concurrent;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Core.Services.Messaging;

/// <summary>
/// What a Mediator message declares about itself for callers: its public summary (<see cref="MessageSummaryAttribute"/>), for a command its
/// change-risk tier (<see cref="ChangeRiskAttribute"/>), and who may send it (<see cref="HumanOnlyAttribute"/>,
/// <see cref="InteractiveSessionOnlyAttribute"/>), and where an agent should look before sending it (<see cref="SeeAlsoAttribute"/>). The one source the OpenAPI document, the AI-agent gate and any other description of the API
/// read. Read once per message type.
/// </summary>
public static class MessageMetadata
{
    private sealed record Declared(string Summary, ChangeRisk? Risk, bool HumanOnly, bool InteractiveSessionOnly, string SeeAlso);

    private static readonly ConcurrentDictionary<Type, Declared> Cache = new();

    /// <summary>The message's public summary; null when it declares none.</summary>
    public static string SummaryOf(Type messageType) => DeclaredOn(messageType).Summary;

    /// <summary>The command's change-risk tier; null for a request, or a command that declares none.</summary>
    public static ChangeRisk? RiskOf(Type messageType) => DeclaredOn(messageType).Risk;

    /// <summary>Whether a call from an AI agent is refused.</summary>
    public static bool IsHumanOnly(Type messageType) => DeclaredOn(messageType).HumanOnly;

    /// <summary>Whether only a person signed in interactively (a JWT session, no API key) may send it.</summary>
    public static bool IsInteractiveSessionOnly(Type messageType) => DeclaredOn(messageType).InteractiveSessionOnly;

    /// <summary>Where an agent should look before sending it; null when the message names nothing.</summary>
    public static string SeeAlsoOf(Type messageType) => DeclaredOn(messageType).SeeAlso;

    private static Declared DeclaredOn(Type messageType) => Cache.GetOrAdd(messageType, Read);

    private static Declared Read(Type messageType) => new(messageType.GetCustomAttribute<MessageSummaryAttribute>()?.Summary, messageType.GetCustomAttribute<ChangeRiskAttribute>()?.Risk, messageType.IsDefined(typeof(HumanOnlyAttribute), true), messageType.IsDefined(typeof(InteractiveSessionOnlyAttribute), true), messageType.GetCustomAttribute<SeeAlsoAttribute>()?.Hint);
}
