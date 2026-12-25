using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Spaces;
using Squid.Message.Commands.Deployments.Channel;

namespace Squid.Core.Services.Plans.Previewers.Channels;

/// <summary>A new channel's preview: its project and lifecycle must be of its space, as the save requires.</summary>
public sealed class CreateChannelPreviewer(ISpaceReferenceValidator spaceReferences) : SpaceReferencesPreviewer<CreateChannelCommand>
{
    protected override Task EnsureReferencesInSpaceAsync(CreateChannelCommand command, CancellationToken ct) => ChannelService.EnsureReferencesInSpaceAsync(spaceReferences, command.Channel?.SpaceId ?? 0, command.Channel, null, ct);
}
