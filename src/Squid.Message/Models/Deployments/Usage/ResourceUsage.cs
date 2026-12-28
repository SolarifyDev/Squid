namespace Squid.Message.Models.Deployments.Usage;

/// <summary>One place that refers to an account or certificate, such as the deployment target that logs in with it.</summary>
public sealed record ResourceUsage
{
    /// <summary>The account or certificate that is referred to.</summary>
    public required int ResourceId { get; init; }

    /// <summary>What refers to it, in words: "deployment target", "machine policy", "variable".</summary>
    public required string UsedByKind { get; init; }

    public required int UsedById { get; init; }

    public string UsedByName { get; init; }

    /// <summary>True for something the caller may not see: only that it exists is said, not what, where or how often.</summary>
    public bool IsHidden { get; init; }

    public static ResourceUsage Hidden(int resourceId) => new() { ResourceId = resourceId, UsedByKind = "hidden", UsedById = 0, IsHidden = true };
}
