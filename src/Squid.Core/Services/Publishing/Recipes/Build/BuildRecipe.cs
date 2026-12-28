using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build;

/// <summary>Builds a Node project that has no Dockerfile on the target, with one Squid writes, and runs it. A project in source that it cannot build still fits, so the person reads why instead of "no recipe fits".</summary>
public sealed class BuildRecipe : IDeployRecipe, IKeepsItsApps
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

        if (BuildRecognition.Read(facts).Problem != null) return new RecipeMatch { Score = CannotBuildScore, Reasons = ["The package is a project without a Dockerfile, and Squid cannot build this one"] };

        return new RecipeMatch { Score = FitsScore, Reasons = ["The package is a Node project without a Dockerfile, which Squid can build"] };
    }

    public bool CanMake(PackageFacts facts) => BuildRecognition.Read(facts).Problem == null;

    public Task<DeploymentPlan> RenderAsync(RecipeRenderContext context, CancellationToken ct)
    {
        var recognised = BuildRecognition.Read(context.Facts);

        if (recognised.Problem != null)
            throw new RecipeInputInvalidException("package", recognised.Problem);

        var plan = BuildPlan.Render(context, recognised.Choices);

        plan.Build = new BuildDescription { Kind = recognised.Choices.Kind == BuildKind.Site ? BuildDescriptionKinds.Static : BuildDescriptionKinds.Node, Dockerfile = BuildDockerfile.Write(recognised.Choices), Choices = [.. recognised.Shown], LeavesOwnDockerfile = context.Facts.Is(PackageFactKeys.MarkerDockerfile) };

        return Task.FromResult(plan);
    }
}
