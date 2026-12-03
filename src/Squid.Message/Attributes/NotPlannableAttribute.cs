namespace Squid.Message.Attributes;

/// <summary>
/// Marks a command that cannot be part of a plan: its request cannot be hashed at plan time and sent again unchanged at apply time (its body
/// is a stream or an uploaded file), or it runs plans itself (applying a plan). Previewing it in a plan answers a blocker naming <see cref="Reason"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class NotPlannableAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}
