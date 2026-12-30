using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Services.Plans.Previewers.ProjectTriggers;

public sealed class EnableProjectTriggerPreviewer(IProjectTriggerPreviewService previewService)
    : ProjectTriggerPreviewerBase<EnableProjectTriggerCommand>(previewService)
{
    protected override Task<ProjectTriggerPreviewResult> ExecutePreviewAsync(EnableProjectTriggerCommand command, CancellationToken ct)
        => PreviewService.PreviewEnableAsync(command, ct);
}
