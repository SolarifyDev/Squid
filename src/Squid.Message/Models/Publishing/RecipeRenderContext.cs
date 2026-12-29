namespace Squid.Message.Models.Publishing;

/// <summary>What a recipe renders from. The package's version is not here: a process does not depend on it, the release selects it.</summary>
public class RecipeRenderContext
{
    public string PackageId { get; set; }

    public PackageFacts Facts { get; set; }

    public List<string> TargetRoles { get; set; } = new();

    /// <summary>Whether the project has variables for the app itself (<see cref="AppVariableNames"/>). Only that they exist: names and values are read when a deployment runs, so changing one never changes the process.</summary>
    public bool PassesVariables { get; set; }

    /// <summary>Whether the app keeps a folder in any of its environments (<see cref="PlanInputNames.KeepFolder"/>). Only that it does: which one is read when a deployment runs.</summary>
    public bool KeepsFiles { get; set; }

    /// <summary>Whether Squid made a database for the app in any of its environments (<see cref="PlanInputNames.Database"/>). Only that it did: whether there is one here is read when a deployment runs.</summary>
    public bool HasDatabase { get; set; }

    /// <summary>The app's parts, checked. Null: it is one program and never was anything else, so the plan is the one it always had. Empty: it is one program now, and parts it had before may still be running.</summary>
    public IReadOnlyList<AppPart> Parts { get; set; }

    /// <summary>The input values the request gave, unchecked. A recipe may only look at whether one was given: the values themselves belong to one environment, so they reach the script as variables and never change the process.</summary>
    public IReadOnlyDictionary<string, string> GivenInputs { get; set; } = new Dictionary<string, string>();
}
