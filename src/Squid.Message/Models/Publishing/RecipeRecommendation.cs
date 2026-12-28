using System.Text.Json.Serialization;
using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Publishing;

/// <summary>How well one recipe fits a package, and why. A <c>Score</c> of 0 means it does not apply.</summary>
public class RecipeMatch
{
    public int Score { get; set; }

    public IReadOnlyList<string> Reasons { get; set; } = Array.Empty<string>();
}

public class RecipeCandidate
{
    public string Kind { get; set; }

    public int Score { get; set; }

    public IReadOnlyList<string> Reasons { get; set; } = Array.Empty<string>();

    /// <summary>The values publishing with this recipe asks for (each a key of the publish request's <c>inputs</c>). Empty when the recipe cannot render a plan for the package: see <see cref="Problem"/>.</summary>
    public List<PlanInput> Inputs { get; set; } = new();

    /// <summary>Why the recipe cannot render a plan for this package (squid.yaml asks for something it cannot do); null when it can.</summary>
    public string Problem { get; set; }

    /// <summary>How Squid would build the project, for a recipe that writes the Dockerfile itself; left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BuildDescription Build { get; set; }

    /// <summary>True when an app published with this recipe gets the environment variables a publish gives; left out otherwise, as by a server that has no variables for apps.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PassesVariables { get; set; }

    /// <summary>The catalog action types of the steps the recipe renders (squid_describe_step_type describes each).</summary>
    public IReadOnlyList<string> ActionTypes { get; set; } = Array.Empty<string>();

    /// <summary>The kinds of target the recipe's steps run on.</summary>
    public IReadOnlyList<ActionTargetKind> TargetKinds { get; set; } = Array.Empty<ActionTargetKind>();

    /// <summary>Whether the environment asked about has an enabled target of one of <see cref="TargetKinds"/>; null when no environment was given.</summary>
    public bool? RunsInEnvironment { get; set; }

    /// <summary>When <see cref="RunsInEnvironment"/> is false: which target kinds the recipe needs and which the environment has.</summary>
    public string EnvironmentMismatch { get; set; }
}

/// <summary>
/// The recipes that fit a package, best first. When <c>squid.yaml</c> names a recipe, that recipe comes first (whatever its score) and the rest follow; when it
/// names one that does not exist, <see cref="UnknownRecipe"/> is that name, <see cref="Candidates"/> is empty and <see cref="ValidKinds"/> lists the real ones.
/// </summary>
public class RecipeSelection
{
    public List<RecipeCandidate> Candidates { get; set; } = new();

    public string RequestedKind { get; set; }

    public string UnknownRecipe { get; set; }

    public List<string> ValidKinds { get; set; } = new();
}

/// <summary>The recipes recommended for one stored package version, with the facts they were scored on. <c>Inspected</c> is false for a version pushed before inspection existed.</summary>
public class RecipeRecommendationsDto
{
    public bool Inspected { get; set; }

    public PackageFacts Facts { get; set; }

    public RecipeSelection Selection { get; set; } = new();

    /// <summary>The environment the recipes were checked against; null when none was given.</summary>
    public int? EnvironmentId { get; set; }

    /// <summary>The kinds of the environment's enabled targets; empty when no environment was given or it has none.</summary>
    public List<ActionTargetKind> EnvironmentTargetKinds { get; set; } = new();
}
