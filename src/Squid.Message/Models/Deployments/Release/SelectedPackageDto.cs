namespace Squid.Message.Models.Deployments.Release;

public class SelectedPackageDto
{
    public string ActionName { get; set; }
    public string PackageReferenceName { get; set; } = string.Empty;
    public string Version { get; set; }

    /// <summary>True when this is a built-in feed version whose file was removed after its deployments ended: the release cannot be deployed until the same file is uploaded again.</summary>
    public bool PackageNoLongerStored { get; set; }
}
