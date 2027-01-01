using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;

/// <summary>Projects with one ASP.NET Core web project, alone or in a solution with others it uses.</summary>
public sealed class DotNetBuild : IBuildKind
{
    public string Language => "dotnet";

    public string Title => ".NET";

    public bool Owns(PackageFacts facts) => facts.Findings?.Exists(f => f.Key == PackageFindingKeys.Language && f.Value == Language) == true;

    public BuildDraft Read(PackageFacts facts, string runtimeBefore = null)
    {
        var (choices, shown, problem) = DotNetRecognition.Read(facts, runtimeBefore);

        return problem != null ? new BuildDraft { Problem = problem } : DraftOf(choices) with { Shown = shown };
    }

    public static BuildDraft DraftOf(DotNetBuildChoices choices) => new()
    {
        Kind = BuildDescriptionKinds.DotNet,
        Dockerfile = DotNetDockerfile.Write(choices),
        RefusesLoginsOfPackages = true,
        TakesPort = true
    };
}
