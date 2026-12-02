using Squid.Message.Enums;

namespace Squid.Message.Attributes;

/// <summary>How much a command can change or break when it is sent (<see cref="Enums.ChangeRisk"/>). Every command declares one; a request (a read) never does.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ChangeRiskAttribute(ChangeRisk risk) : Attribute
{
    public ChangeRisk Risk { get; } = risk;
}
