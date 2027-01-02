using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Services.Plans.Previewers.ProjectTriggers;

public sealed class UpdateProjectTriggerPreviewer(IProjectTriggerPreviewService previewService)
    : ProjectTriggerPreviewerBase<UpdateProjectTriggerCommand>(previewService)
{
    protected override Task<ProjectTriggerPreviewResult> ExecutePreviewAsync(UpdateProjectTriggerCommand command, CancellationToken ct)
        => PreviewService.PreviewUpdateAsync(command, ct);
}
