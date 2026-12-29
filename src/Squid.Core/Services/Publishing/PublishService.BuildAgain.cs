using System.Security.Cryptography;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Publishing;

/// <summary>Building a version anew that was built from the same files before. The script uses an image again that it knows; it does not when it is given a value no image has yet.</summary>
public sealed partial class PublishService
{
    private const int BuildAgainBytes = 8;

    // The value goes with the version, so another release whose variables are refreshed by hand does not take it for its own. The next publish clears it, and nothing is written for an app that never had one.
    private async Task DecideAboutBuildingAgainAsync(CancellationToken ct)
    {
        if (_ctx.Command.BuildAgain)
        {
            EnsureSquidBuildsIt();
            _ctx.InputValues[PlanInputNames.BuildAgain] = $"{_ctx.Package.Version} {Convert.ToHexString(RandomNumberGenerator.GetBytes(BuildAgainBytes)).ToLowerInvariant()}";
        }
        else if (await HasBuiltAgainAsync(ct).ConfigureAwait(false))
        {
            _ctx.InputValues[PlanInputNames.BuildAgain] = string.Empty;
        }
    }

    private void EnsureSquidBuildsIt()
    {
        if (IsBuiltWithoutOwnDockerfile) return;

        throw new RecipeInputInvalidException(PlanInputNames.BuildAgain, "only an app that Squid builds without a Dockerfile of the project can be built again. Leave it out to publish this one");
    }

    private async Task<bool> HasBuiltAgainAsync(CancellationToken ct)
    {
        if (_ctx.Project == null) return false;

        return !string.IsNullOrEmpty(await publishedProjects.FindEnvironmentVariableValueAsync(_ctx.Project.VariableSetId, PlanInputVariables.Name(PlanInputNames.BuildAgain), _ctx.Command.EnvironmentId, ct).ConfigureAwait(false));
    }

    private async Task<bool> CannotBuildAgainAsync(ReleaseEntity release, CancellationToken ct) => _ctx.Command.BuildAgain && !OwnStepsReview.Mention(await StepsOfAsync(release, ct).ConfigureAwait(false), PlanInputVariables.Name(PlanInputNames.BuildAgain));
}
