using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.Core.Services.Publishing;

public sealed class RecipeRecommendationService(IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IDeployRecipeRegistry registry) : IRecipeRecommendationService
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

        foreach (var candidate in selection.Candidates) await AddInputsAsync(candidate, package.PackageId, facts, ct).ConfigureAwait(false);

        return new RecipeRecommendationsDto { Inspected = true, Facts = facts, Selection = selection };
    }

    // The inputs are what the rendered plan declares, so a recipe never states them twice; a recipe that cannot render a plan for this package says why instead,
    // and one that fails says so: one recipe never fails the whole answer.
    private async Task AddInputsAsync(RecipeCandidate candidate, string packageId, PackageFacts facts, CancellationToken ct)
    {
        try
        {
            var plan = await registry.Find(candidate.Kind).RenderAsync(new RecipeRenderContext { PackageId = packageId, Facts = facts }, ct).ConfigureAwait(false);

            candidate.Inputs = plan.Inputs;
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
}
