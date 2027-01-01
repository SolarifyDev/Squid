namespace Squid.Core.Services.Publishing;

/// <summary>Where a publish may deploy to, for a caller that chose the targets themselves instead of naming roles and a port. No machine ids: every target of the roles. With a project id the package goes to that project or is refused, and no project is made. With a SHA-256 the version is published only while its file is that one; with a deployment id only while the project has no newer deployment. Publishes that build again for the same request build once.</summary>
public sealed record PublishPlacement(IReadOnlyCollection<int> MachineIds, int? ProjectId = null, string PackageSha256 = null, int? SeenDeploymentId = null, Guid? BuildAgainRequest = null);
