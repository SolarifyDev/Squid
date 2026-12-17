using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Message.Models.Deployments.Execution;

public class ActionExecutionContext
{
    public DeploymentStepDto Step { get; set; }

    public DeploymentActionDto Action { get; set; }

    public List<VariableDto> Variables { get; set; }

    public string ReleaseVersion { get; set; }

    public List<SelectedPackageDto> SelectedPackages { get; set; } = new();

    /// <summary>
    /// Local file paths of the packages this action referenced, keyed by package reference name (the package id). Populated
    /// before <c>DescribeIntentAsync</c> so package-sourced actions can read a file from the acquired archive.
    /// </summary>
    public Dictionary<string, string> AcquiredPackagePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
