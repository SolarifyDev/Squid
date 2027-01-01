using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Ephemeral;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Requests.Deployments.Release;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Release;

public class GetReleaseDetailRequestHandler(IReleaseDataProvider releaseDataProvider, IReleaseSelectedPackageDataProvider selectedPackageDataProvider, IBuiltInReleasePackageState builtInPackages)
    : IRequestHandler<GetReleaseDetailRequest, GetReleaseDetailResponse>
{
    public async Task<GetReleaseDetailResponse> Handle(IReceiveContext<GetReleaseDetailRequest> context, CancellationToken cancellationToken)
    {
        var release = await releaseDataProvider.GetReleaseByIdAsync(context.Message.ReleaseId, cancellationToken).ConfigureAwait(false);

        if (release == null)
            throw new ReleaseNotFoundException(context.Message.ReleaseId);

        var packages = await selectedPackageDataProvider.GetByReleaseIdAsync(release.Id, cancellationToken).ConfigureAwait(false);
        var noLongerStored = (await builtInPackages.ListNoLongerStoredAsync(release.Id, cancellationToken).ConfigureAwait(false)).Select(p => p.SelectionId).ToHashSet();

        var response = new GetReleaseDetailResponse
        {
            Data = new ReleaseDetailDto
            {
                Id = release.Id,
                Version = release.Version,
                ProjectId = release.ProjectId,
                ChannelId = release.ChannelId,
                SpaceId = release.SpaceId,
                CreatedDate = release.CreatedDate,
                LastModifiedDate = release.LastModifiedDate,
                SelectedPackages = packages.Select(p => new SelectedPackageDto
                {
                    ActionName = p.ActionName,
                    PackageReferenceName = p.PackageReferenceName,
                    Version = p.Version,
                    PackageNoLongerStored = noLongerStored.Contains(p.Id)
                }).ToList()
            }
        };

        if (context.Message.IncludeDeploymentSummary)
            await releaseDataProvider.PopulateDeploymentSummaryAsync(response.Data, cancellationToken).ConfigureAwait(false);
        return response;
    }
}
