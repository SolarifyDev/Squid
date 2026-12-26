using Squid.Message.Enums;

namespace Squid.Message.Models.Machines;

/// <summary>What one health check found out about a machine.</summary>
public sealed record MachineHealth(MachineHealthStatus Status, string Detail, DateTimeOffset CheckedAt, DateTimeOffset? UnavailableSince);
