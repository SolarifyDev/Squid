using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Apps;

public interface IAppStepsService : IScopedDependency
{
    /// <summary>Whether the app's steps are still as Squid made them, and what has to be known to decide about them when they are not.</summary>
    Task<AppStepsDto> GetAsync(int spaceId, int projectId, CancellationToken ct);
}

public sealed class AppStepsService(IAppPlacementDataProvider apps, IBuiltInFeedLocator feeds, IOwnStepsGuard ownSteps) : IAppStepsService
{
    public async Task<AppStepsDto> GetAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var app = await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);
        var feed = await feeds.GetAsync(spaceId, ct).ConfigureAwait(false);
        var review = await ownSteps.ReviewAsync(app, feed.Id, [], ct).ConfigureAwait(false);

        if (review == null) return new AppStepsDto();
        if (!review.AreChanged) return new AppStepsDto { Names = review.Names };

        var changed = await ownSteps.DescribeAsync(review, app.Id, StepsQuestion.KeepOrReplace, ct).ConfigureAwait(false);

        return new AppStepsDto { Names = changed.Names, Changed = true, Kept = review.AreKept, Sha256 = changed.Sha256, VersionWithThem = changed.VersionWithThem };
    }
}
