using Squid.Message.Enums;

namespace Squid.Message.Models.Plans;

/// <summary>One existing resource a plan names, with the stamp that changes whenever the resource changes.</summary>
public sealed record StampedResource(ResourceKind Kind, int Id, string Stamp);
