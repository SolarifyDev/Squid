using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.StaticSite;

/// <summary>Serves a package that holds an <c>index.html</c> with a Caddy container: the package is extracted on the target and mounted read-only as the site.</summary>
public sealed class StaticSiteRecipe : IDeployRecipe
{
    public const string RecipeKind = "static-site";
    /// <summary>An exact version, so a deployment never runs a different server than the one this recipe was tested with.</summary>
    public const string ServerImage = "caddy:2.11.9";
    public const int ServerPort = 80;
    public const int FitsScore = 70;
    public const int DockerfilePresentScore = 20;
    public const int NotBuiltScore = 10;

    private const string RunStepName = "Serve site";
    internal const string Template = "StaticSite";

    public string Kind => RecipeKind;

    public RecipeDeclaration Declaration => ContainerAppPlan.Declaration;

    public RecipeMatch Match(PackageFacts facts)
    {
        if (!facts.Is(PackageFactKeys.MarkerIndexHtml)) return new RecipeMatch { Reasons = ["The package has no index.html"] };

        var reasons = new List<string> { $"The package has an index.html in '{IndexFolder(facts)}'" };

        if (NotBuiltYet(facts) is { } framework)
            return new RecipeMatch { Score = NotBuiltScore, Reasons = [.. reasons, $"It is the source of a {framework} site, which has to be built before it can be shown"] };

        if (!facts.Is(PackageFactKeys.MarkerDockerfile)) return new RecipeMatch { Score = FitsScore, Reasons = reasons };

        reasons.Add("The package also has a Dockerfile, which says it is meant to run as an app");

        return new RecipeMatch { Score = DockerfilePresentScore, Reasons = reasons };
    }

    public Task<DeploymentPlan> RenderAsync(RecipeRenderContext context, CancellationToken ct)
    {
        if (NotBuiltYet(context.Facts) is { } framework)
            throw new RecipeInputInvalidException("package", $"it is the source of a {framework} site. Build it first (usually 'npm run build'), then upload the folder the build made, or the whole project with that folder in it");

        var values = ContainerAppPlan.CommonValues(context, ContainerAppPlan.HealthPath(context.Facts), ServerPort);

        values["SiteSubPath"] = ShellQuote.Literal("archive.root", ContainerAppPlan.SubPath(context.Facts, IndexFolder(context.Facts)));
        values["ServerImage"] = ShellQuote.Literal("serverImage", ServerImage);

        return Task.FromResult(ContainerAppPlan.Build(context, Declaration, RunStepName, RecipeScript.Render(Template, values)));
    }

    private static string IndexFolder(PackageFacts facts)
    {
        var found = facts.Get(PackageFactKeys.MarkerIndexHtmlDir) ?? FileMarkerInspector.RootFolder;

        return SourceFramework(facts) == null ? found : facts.Get(PackageFactKeys.MarkerIndexHtmlBuiltDir) ?? found;
    }

    // Whoever names this recipe in squid.yaml knows the project better than these rules do.
    private static string NotBuiltYet(PackageFacts facts)
    {
        if (facts.Get(PackageFactKeys.MarkerIndexHtmlBuiltDir) != null || string.Equals(facts.Get(PackageFactKeys.SquidRecipe)?.Trim(), RecipeKind, StringComparison.OrdinalIgnoreCase)) return null;

        return SourceFramework(facts);
    }

    /// <summary>The framework that builds the page the package holds the source of; null when the page can be shown as it is.</summary>
    private static string SourceFramework(PackageFacts facts)
    {
        if (!facts.Is(PackageFactKeys.NodeBuildScript) || FileMarkerInspector.BuildOutputFolders.Contains(facts.Get(PackageFactKeys.MarkerIndexHtmlDir))) return null;

        return facts.Findings?.Find(f => f.Key == PackageFindingKeys.Framework && StackRules.BuildTheirIndexPage.Contains(f.Value))?.Value;
    }
}
