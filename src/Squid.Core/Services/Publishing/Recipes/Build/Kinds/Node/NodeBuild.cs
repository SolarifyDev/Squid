using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;

/// <summary>Projects with a <c>package.json</c>: programs that Node runs, and sites whose files a build makes.</summary>
public sealed class NodeBuild : IBuildKind
{
    public string Language => "node";

    public string Title => "Node";

    public bool Owns(PackageFacts facts) => facts.Is(PackageFactKeys.NodePackageJson);

    public BuildDraft Read(PackageFacts facts, string runtimeBefore = null)
    {
        var recognised = BuildRecognition.Read(facts, runtimeBefore);

        return recognised.Problem != null ? new BuildDraft { Problem = recognised.Problem } : DraftOf(recognised.Choices) with { Shown = recognised.Shown };
    }

    public static BuildDraft DraftOf(BuildChoices choices) => new()
    {
        Kind = choices.Kind == BuildKind.Site ? BuildDescriptionKinds.Static : BuildDescriptionKinds.Node,
        Dockerfile = BuildDockerfile.Write(choices),
        ProjectFile = "package.json",
        TakesPort = choices.Kind != BuildKind.Site,
        NodeToTell = choices.NodeIsNotTheOneAsked ? (int)choices.Node : null
    };
}
