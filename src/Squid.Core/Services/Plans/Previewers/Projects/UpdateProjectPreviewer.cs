using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Spaces;
using Squid.Message.Commands.Deployments.Project;
using StoredProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Plans.Previewers.Projects;

/// <summary>
/// A project edit's preview: what it newly references must be of the stored project's space, as the save requires; what the project already
/// references keeps saving. A project that does not exist is left to the apply, which answers it as not found.
/// </summary>
public sealed class UpdateProjectPreviewer(ISpaceReferenceValidator spaceReferences, IRepository repository) : SpaceReferencesPreviewer<UpdateProjectCommand>
{
    protected override async Task EnsureReferencesInSpaceAsync(UpdateProjectCommand command, CancellationToken ct)
    {
        var stored = await repository.QueryNoTracking<StoredProject>(p => p.Id == command.Id).SingleOrDefaultAsync(ct).ConfigureAwait(false);

        if (stored == null) return;

        await ProjectService.EnsureReferencesInSpaceAsync(spaceReferences, stored.SpaceId, command.Project, stored, ct).ConfigureAwait(false);
    }
}
