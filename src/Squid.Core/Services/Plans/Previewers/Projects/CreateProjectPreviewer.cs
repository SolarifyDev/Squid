using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Spaces;
using Squid.Message.Commands.Deployments.Project;

namespace Squid.Core.Services.Plans.Previewers.Projects;

/// <summary>A new project's preview: its project group, lifecycle, library variable sets and source project must be of its space, as the save requires.</summary>
public sealed class CreateProjectPreviewer(ISpaceReferenceValidator spaceReferences) : SpaceReferencesPreviewer<CreateProjectCommand>
{
    protected override Task EnsureReferencesInSpaceAsync(CreateProjectCommand command, CancellationToken ct) => ProjectService.EnsureReferencesInSpaceAsync(spaceReferences, command.Project?.SpaceId ?? 0, command.Project, null, ct);
}
