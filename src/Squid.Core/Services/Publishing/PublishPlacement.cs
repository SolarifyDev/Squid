namespace Squid.Core.Services.Publishing;

/// <summary>Where a publish may deploy to, for a caller that chose the targets themselves instead of naming roles and a port. No machine ids: every target of the roles. With a project id the package goes to that project or is refused, and no project is made.</summary>
public sealed record PublishPlacement(IReadOnlyCollection<int> MachineIds, int? ProjectId = null);
