using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Services.Plans.Previewers.ProjectTriggers;

public sealed class DeleteProjectTriggerPreviewer(IProjectTriggerPreviewService previewService)
    : ProjectTriggerPreviewerBase<DeleteProjectTriggerCommand>(previewService)
{
    protected override Task<ProjectTriggerPreviewResult> ExecutePreviewAsync(DeleteProjectTriggerCommand command, CancellationToken ct)
        => PreviewService.PreviewDeleteAsync(command, ct);
}
