using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Publishing;

/// <summary>
/// What a recipe produces and needs, as data: the catalog action types of the steps it renders, the kinds of target those steps run on, and the inputs the person
/// publishing gives. Guard tests render every recipe and hold its plans to this, so what is declared is what is produced.
/// </summary>
public class RecipeDeclaration
{
    /// <summary>The action types of every step the recipe renders, each one the step catalog lists.</summary>
    public IReadOnlyList<string> ActionTypes { get; init; } = [];

    /// <summary>The kinds of target the rendered steps work on: a subset of what every produced action type accepts, narrower when the steps need more (a Docker host).</summary>
    public IReadOnlyList<ActionTargetKind> TargetKinds { get; init; } = [];

    /// <summary>The inputs every plan the recipe renders asks for.</summary>
    public IReadOnlyList<PlanInput> Inputs { get; init; } = [];

    /// <summary>Inputs only some of its plans ask for, after the others. The plan says which: an app can take a port where a site has none to choose.</summary>
    public IReadOnlyList<PlanInput> InputsOfSome { get; init; } = [];

    /// <summary>Whether the rendered steps hand the app its own variables. An app that has some is not published with a recipe that would leave them out.</summary>
    public bool PassesVariables { get; init; }

    /// <summary>An app that is online never comes to this recipe, or leaves it, because a new version fits another one better: only when the request or <c>squid.yaml</c> names the recipe.</summary>
    public bool ChangesOnlyWhenNamed { get; init; }

    /// <summary>It can run an app of several parts (<see cref="AppPart"/>), and one that had several and is one program now. Publishing refuses parts for any other recipe.</summary>
    public bool RunsParts { get; init; }

    /// <summary>Squid builds the project, which puts its public values into files everybody can read. So every release of such an app is asked about them.</summary>
    public bool Builds { get; init; }
}
