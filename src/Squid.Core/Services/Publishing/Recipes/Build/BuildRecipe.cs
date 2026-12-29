using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build;

/// <summary>Builds a project that has no Dockerfile on the target, with one Squid writes, and runs it. What it is written in is known only to the <see cref="IBuildKind"/> it belongs to. A project in source that it cannot build still fits, so the person reads why instead of "no recipe fits".</summary>
public sealed class BuildRecipe(IEnumerable<IBuildKind> kinds) : IDeployRecipe, IKeepsItsApps
{
    public const string RecipeKind = "build";
    public const int FitsScore = 60;

    /// <summary>Below every other recipe: whatever else can run the package is the better answer.</summary>
    public const int CannotBuildScore = 5;

    public string Kind => RecipeKind;

    public RecipeDeclaration Declaration => BuildPlan.Declaration;

    public RecipeMatch Match(PackageFacts facts)
    {
        if (facts.Is(PackageFactKeys.MarkerDockerfile)) return new RecipeMatch { Reasons = ["The package has a Dockerfile of its own"] };

        if (!facts.Is(PackageFactKeys.NodePackageJson) && facts.Findings?.Exists(f => f.Key == PackageFindingKeys.Language) != true) return new RecipeMatch { Reasons = ["The package holds no project in a language Squid knows"] };

        if (Read(facts).Problem != null) return new RecipeMatch { Score = CannotBuildScore, Reasons = ["The package is a project without a Dockerfile, and Squid cannot build this one"] };

        return new RecipeMatch { Score = FitsScore, Reasons = ["The package is a Node project without a Dockerfile, which Squid can build"] };
    }

    public bool CanMake(PackageFacts facts) => Read(facts).Problem == null;

    public Task<DeploymentPlan> RenderAsync(RecipeRenderContext context, CancellationToken ct)
    {
        var draft = Read(context.Facts, context.RuntimeBefore);

        if (draft.Problem != null)
            throw new RecipeInputInvalidException("package", draft.Problem);

        var plan = BuildPlan.Render(context, draft);

        plan.Build = new BuildDescription { Kind = draft.Kind, Dockerfile = draft.Dockerfile, Choices = [.. draft.Shown], LeavesOwnDockerfile = context.Facts.Is(PackageFactKeys.MarkerDockerfile) };

        return Task.FromResult(plan);
    }

    private BuildDraft Read(PackageFacts facts, string runtimeBefore = null) => kinds.FirstOrDefault(k => k.Owns(facts))?.Read(facts, runtimeBefore) ?? new BuildDraft { Problem = ProblemOfNoKind(facts) };

    private static string ProblemOfNoKind(PackageFacts facts) => facts.Findings?.Find(f => f.Key == PackageFindingKeys.Language && f.Value != BuildDescriptionKinds.Node) is { } language
        ? $"Squid cannot build a project in {language.Value} yet. Add a Dockerfile to the project, then it works"
        : "the project has no package.json at its top. Squid can build Node projects only so far; add a Dockerfile to the project, then it works";
}
