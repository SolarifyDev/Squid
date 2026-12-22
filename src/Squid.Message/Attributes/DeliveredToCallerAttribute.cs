namespace Squid.Message.Attributes;

/// <summary>
/// Marks a <see cref="SecretFieldAttribute"/> value of a response whose purpose is to be handed to the caller to act on (a plan's token, which the
/// caller sends back to apply it): an AI agent's answer carries it as it is, where every other secret of an answer to an AI agent is masked. It is
/// still a secret everywhere else (a log, an idempotency record, the OpenAPI). Only for a value that is useless unless the caller holds it.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DeliveredToCallerAttribute : Attribute
{
}
