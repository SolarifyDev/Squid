using Squid.Core.Services.Packages.BuiltIn.Ephemeral;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;

namespace Squid.Core.Services.Deployments.Validation.Rules;

/// <summary>Refuses a deployment of a release whose built-in package was an ephemeral upload whose file has been removed: uploading the same file again restores it.</summary>
public sealed class BuiltInPackageStoredValidationRule(IBuiltInReleasePackageState packages) : IDeploymentValidationRule
{
    public int Order => 510;

    public bool Supports(DeploymentValidationStage stage) => stage is DeploymentValidationStage.Precheck or DeploymentValidationStage.Create;

    public async Task EvaluateAsync(DeploymentValidationContext context, DeploymentValidationReport report, CancellationToken cancellationToken = default)
    {
        var missing = await packages.ListNoLongerStoredAsync(context.ReleaseId, cancellationToken).ConfigureAwait(false);

        foreach (var package in missing.DistinctBy(p => (p.PackageId, p.Version)))
            report.AddBlockingIssue(DeploymentValidationIssueCode.PackageNoLongerStored, BuiltInPackageNoLongerStoredException.Describe(package.PackageId, package.Version));
    }
}
