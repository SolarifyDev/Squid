namespace Squid.Core.Services.Publishing;

/// <summary>Where a publish may deploy to, for a caller that chose the targets themselves instead of naming roles and a port. No machine ids: every target of the roles.</summary>
public sealed record PublishPlacement(IReadOnlyCollection<int> MachineIds);
