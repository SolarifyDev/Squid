using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Services.Plans.Previewers.ProjectTriggers;

public sealed class CreateProjectTriggerPreviewer(IProjectTriggerPreviewService previewService)
    : ProjectTriggerPreviewerBase<CreateProjectTriggerCommand>(previewService)
{
    protected override Task<ProjectTriggerPreviewResult> ExecutePreviewAsync(CreateProjectTriggerCommand command, CancellationToken ct)
        => PreviewService.PreviewCreateAsync(command, ct);
}
