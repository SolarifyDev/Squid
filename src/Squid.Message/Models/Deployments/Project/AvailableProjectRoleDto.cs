namespace Squid.Message.Models.Deployments.Project;

/// <summary>A role the caller may give on one project, and where.</summary>
public class AvailableProjectRoleDto
{
    public int UserRoleId { get; set; }

    public string Name { get; set; }

    public string Description { get; set; }

    public bool IsBuiltIn { get; set; }

    /// <summary>What the role allows.</summary>
    public List<string> Permissions { get; set; } = [];

    /// <summary>Whether the caller may give it in every environment, later ones too. A role they may give in none is not listed at all.</summary>
    public bool AllEnvironments { get; set; }

    /// <summary>The only environments the caller may give it in, never none of them; empty when they may give it in all.</summary>
    public List<int> EnvironmentIds { get; set; } = [];
}
