namespace Squid.Message.Models.Deployments.Environment;

public class EnvironmentDto : IBaseModel
{
    public int Id { get; set; }

    public int SpaceId { get; set; }

    public string Slug { get; set; }

    public string Name { get; set; }

    public string Description { get; set; }

    public int SortOrder { get; set; }

    public bool UseGuidedFailure { get; set; }

    public bool AllowDynamicInfrastructure { get; set; }

    /// <summary>Whether an AI agent's change to this environment needs a person's approval. Read-only here: only <c>UpdateEnvironmentProtectionCommand</c> changes it.</summary>
    public bool IsProtected { get; set; }

    public DateTimeOffset LastModifiedDate { get; set; }

    public int LastModifiedBy { get; set; }
}
