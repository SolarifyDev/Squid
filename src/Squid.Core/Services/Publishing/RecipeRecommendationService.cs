using Squid.Core.Services.Machines;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.Core.Services.Publishing;

public sealed class RecipeRecommendationService(IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IDeployRecipeRegistry registry, IEnvironmentTargetKindReader targetKinds, IPublicValueGuard publicValues) : IRecipeRecommendationService
{
    /// <summary>What a recipe that failed for another reason than the package says: what failed stays in the server log, it may name internals.</summary>
    public const string CouldNotRender = "The recipe could not render a plan for this package; the server log has the details.";

    public async Task<RecipeRecommendationsDto> GetAsync(GetRecipeRecommendationsRequest request, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(request.SpaceId.GetValueOrDefault(), ct).ConfigureAwait(false);
        var package = await packages.GetAsync(feed.Id, request.PackageId ?? string.Empty, request.Version ?? string.Empty, ct).ConfigureAwait(false);

        if (package == null)
            throw new BuiltInPackageNotFoundException(feed.Id, request.PackageId, request.Version);

        var facts = PackageFactsJson.Deserialize(package.Facts);

        if (facts == null) return new RecipeRecommendationsDto();

        var selection = registry.Select(facts);
        var environment = await ReadEnvironmentAsync(request.EnvironmentId, package.SpaceId, ct).ConfigureAwait(false);

        foreach (var candidate in selection.Candidates) await DescribeAsync(candidate, package.PackageId, facts, environment, ct).ConfigureAwait(false);

        await AddPublicValuesAsync(selection, package, ct).ConfigureAwait(false);

        selection.Candidates = RankByEnvironment(selection).ToList();

        return new RecipeRecommendationsDto { Inspected = true, Facts = facts, Selection = selection, EnvironmentId = environment?.EnvironmentId, EnvironmentTargetKinds = environment?.TargetKinds ?? [] };
    }

    private async Task DescribeAsync(RecipeCandidate candidate, string packageId, PackageFacts facts, EnvironmentTargetKindsDto environment, CancellationToken ct)
    {
        var recipe = registry.Find(candidate.Kind);

        candidate.ActionTypes = recipe.Declaration.ActionTypes;
        candidate.TargetKinds = recipe.Declaration.TargetKinds;
        candidate.PassesVariables = recipe.Declaration.PassesVariables ? true : null;

        await AddInputsAsync(candidate, recipe, packageId, facts, ct).ConfigureAwait(false);

        if (environment != null) FitEnvironment(candidate, environment);
    }

    // The inputs are what the rendered plan declares, so a recipe never states them twice; a recipe that cannot render a plan for this package says why instead,
    // and one that fails says so: one recipe never fails the whole answer.
    private static async Task AddInputsAsync(RecipeCandidate candidate, IDeployRecipe recipe, string packageId, PackageFacts facts, CancellationToken ct)
    {
        try
        {
            var plan = await recipe.RenderAsync(new RecipeRenderContext { PackageId = packageId, Facts = facts }, ct).ConfigureAwait(false);

            candidate.Inputs = plan.Inputs;
            candidate.Build = plan.Build;
        }
        catch (RecipeInputInvalidException ex)
        {
            candidate.Problem = ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Recipe {Recipe} could not render a plan for package {PackageId}", candidate.Kind, packageId);

            candidate.Problem = CouldNotRender;
        }
    }

    private async Task AddPublicValuesAsync(RecipeSelection selection, Persistence.Entities.Deployments.BuiltInPackage package, CancellationToken ct)
    {
        foreach (var candidate in selection.Candidates.Where(c => c.Build != null))
        {
            var review = await publicValues.ReviewAsync(package, ct).ConfigureAwait(false);

            candidate.Build.PublicValues = review.Shown;
            candidate.Problem = publicValues.ProblemOf(review);
        }
    }

    // ── The environment ─────────────────────────────────────────────────────

    private async Task<EnvironmentTargetKindsDto> ReadEnvironmentAsync(int? environmentId, int spaceId, CancellationToken ct) => environmentId is { } id ? await targetKinds.GetAsync(spaceId, id, ct).ConfigureAwait(false) : null;

    private static void FitEnvironment(RecipeCandidate candidate, EnvironmentTargetKindsDto environment)
    {
        candidate.RunsInEnvironment = candidate.TargetKinds.Any(environment.TargetKinds.Contains);

        if (candidate.RunsInEnvironment == true) return;

        var has = environment.TargetKinds.Count == 0 ? "has no enabled targets" : $"has only {string.Join(", ", environment.TargetKinds)} targets";

        candidate.EnvironmentMismatch = $"The recipe runs on {string.Join(", ", candidate.TargetKinds)} targets, but environment '{environment.EnvironmentName}' {has}.";
    }

    // The recipes that run in the environment come first, each group best score first as the registry ranked it; the one squid.yaml names stays first.
    private static IEnumerable<RecipeCandidate> RankByEnvironment(RecipeSelection selection)
    {
        var forced = string.IsNullOrWhiteSpace(selection.RequestedKind) ? 0 : Math.Min(1, selection.Candidates.Count);

        return selection.Candidates.Take(forced).Concat(selection.Candidates.Skip(forced).OrderByDescending(c => c.RunsInEnvironment != false));
    }
}
