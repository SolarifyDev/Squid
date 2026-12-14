using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Services.Plans.Previewers.ProjectTriggers;

public sealed class DisableProjectTriggerPreviewer(IProjectTriggerPreviewService previewService)
    : ProjectTriggerPreviewerBase<DisableProjectTriggerCommand>(previewService)
{
    protected override Task<ProjectTriggerPreviewResult> ExecutePreviewAsync(DisableProjectTriggerCommand command, CancellationToken ct)
        => PreviewService.PreviewDisableAsync(command, ct);
}
