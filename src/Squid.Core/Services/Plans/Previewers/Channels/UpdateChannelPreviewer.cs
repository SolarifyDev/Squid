using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Spaces;
using Squid.Message.Commands.Deployments.Channel;

namespace Squid.Core.Services.Plans.Previewers.Channels;

/// <summary>
/// A channel edit's preview, as the save checks it: the channel the canonical update names keeps what it already references and newly
/// references only its own space's project and lifecycle; a legacy update, which names no channel, is checked as a new channel. A channel that
/// does not exist is left to the apply, which answers it as not found.
/// </summary>
public sealed class UpdateChannelPreviewer(ISpaceReferenceValidator spaceReferences, IRepository repository) : SpaceReferencesPreviewer<UpdateChannelCommand>
{
    protected override async Task EnsureReferencesInSpaceAsync(UpdateChannelCommand command, CancellationToken ct)
    {
        if (command.Id is not { } id)
        {
            await ChannelService.EnsureReferencesInSpaceAsync(spaceReferences, command.Channel?.SpaceId ?? 0, command.Channel, null, ct).ConfigureAwait(false);
            return;
        }

        var stored = await repository.QueryNoTracking<Channel>(c => c.Id == id).SingleOrDefaultAsync(ct).ConfigureAwait(false);

        if (stored == null) return;

        await ChannelService.EnsureReferencesInSpaceAsync(spaceReferences, stored.SpaceId, command.Channel, stored, ct).ConfigureAwait(false);
    }
}
