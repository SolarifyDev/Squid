namespace Squid.Message.Models.Publishing;

/// <summary>What a recipe renders from. The package's version is not here: a process does not depend on it, the release selects it.</summary>
public class RecipeRenderContext
{
    public string PackageId { get; set; }

    public PackageFacts Facts { get; set; }

    public List<string> TargetRoles { get; set; } = new();

    /// <summary>The input values the request gave, unchecked. A recipe may only look at whether one was given: the values themselves belong to one environment, so they reach the script as variables and never change the process.</summary>
    public IReadOnlyDictionary<string, string> GivenInputs { get; set; } = new Dictionary<string, string>();
}
