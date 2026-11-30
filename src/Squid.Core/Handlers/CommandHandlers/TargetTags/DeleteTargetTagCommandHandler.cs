using Squid.Core.Services.TargetTags;
using Squid.Core.Services.TargetTags.Exceptions;
using Squid.Message.Commands.TargetTag;
using Squid.Message.Events.TargetTag;

namespace Squid.Core.Handlers.CommandHandlers.TargetTags;

public class DeleteTargetTagCommandHandler : ICommandHandler<DeleteTargetTagCommand, DeleteTargetTagResponse>
{
    private readonly ITargetTagDataProvider _dataProvider;

    public DeleteTargetTagCommandHandler(ITargetTagDataProvider dataProvider)
    {
        _dataProvider = dataProvider;
    }

    public async Task<DeleteTargetTagResponse> Handle(IReceiveContext<DeleteTargetTagCommand> context, CancellationToken cancellationToken)
    {
        var (id, spaceId) = (context.Message.Id, context.Message.SpaceId!.Value);

        var tag = await _dataProvider.GetByIdInSpaceAsync(id, spaceId, cancellationToken).ConfigureAwait(false) ?? throw new TargetTagNotFoundException(id, spaceId);

        await _dataProvider.DeleteAsync([tag], cancellationToken: cancellationToken).ConfigureAwait(false);

        await context.PublishAsync(new TargetTagDeletedEvent { Data = new DeleteTargetTagsResponseData { FailIds = [] } }, cancellationToken).ConfigureAwait(false);

        return new DeleteTargetTagResponse();
    }
}
