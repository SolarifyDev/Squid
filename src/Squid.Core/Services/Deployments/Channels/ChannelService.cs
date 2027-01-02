using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Channels.Exceptions;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Core.Services.Spaces;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Enums;
using Squid.Message.Events.Deployments.Channel;
using Squid.Message.Models.Deployments.Channel;
using Squid.Message.Requests.Deployments.Channel;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Channels;

public interface IChannelService : IScopedDependency
{
    Task<ChannelCreatedEvent> CreateChannelAsync(CreateChannelCommand command, CancellationToken cancellationToken);
    
    Task<ChannelUpdatedEvent> UpdateChannelAsync(UpdateChannelCommand command, CancellationToken cancellationToken);
    
    Task<ChannelDeletedEvent> DeleteChannelsAsync(DeleteChannelsCommand command, CancellationToken cancellationToken);
    
    Task<GetChannelsResponse> GetChannelsAsync(GetChannelsRequest request, CancellationToken cancellationToken);

    Task<ListChannelsResponse> ListChannelsAsync(ListChannelsRequest request, CancellationToken cancellationToken);

    Task<GetChannelResponse> GetChannelAsync(GetChannelRequest request, CancellationToken cancellationToken);
}

public class ChannelService : IChannelService
{
    private readonly IMapper _mapper;
    private readonly IChannelDataProvider _channelDataProvider;
    private readonly ISpaceReferenceValidator _spaceReferences;
    private readonly IRepository _repository;
    private readonly IGenericDataProvider _genericDataProvider;

    public ChannelService(
        IMapper mapper,
        IChannelDataProvider channelDataProvider,
        ISpaceReferenceValidator spaceReferences,
        IRepository repository = null,
        IGenericDataProvider genericDataProvider = null)
    {
        _mapper = mapper;
        _channelDataProvider = channelDataProvider;
        _spaceReferences = spaceReferences;
        _repository = repository;
        _genericDataProvider = genericDataProvider;
    }
    
    public async Task<ChannelCreatedEvent> CreateChannelAsync(CreateChannelCommand command, CancellationToken cancellationToken)
    {
        var channel = await MapNewChannelAsync(command.Channel, cancellationToken).ConfigureAwait(false);
        
        await _channelDataProvider.AddChannelAsync(channel, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ChannelCreatedEvent
        {
            Data = _mapper.Map<ChannelDto>(channel)
        };
    }

    public async Task<ChannelUpdatedEvent> UpdateChannelAsync(UpdateChannelCommand command, CancellationToken cancellationToken)
    {
        var channel = command.Id is { } id ? await MapOntoStoredChannelAsync(id, command.Channel, cancellationToken).ConfigureAwait(false) : await MapNewChannelAsync(command.Channel, cancellationToken).ConfigureAwait(false);

        await _channelDataProvider.UpdateChannelAsync(channel, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ChannelUpdatedEvent
        {
            Data = _mapper.Map<ChannelDto>(channel)
        };
    }

    public async Task<ChannelDeletedEvent> DeleteChannelsAsync(DeleteChannelsCommand command, CancellationToken cancellationToken)
    {
        List<Channel> channels = [];

        async Task DeleteChannelsCoreAsync(CancellationToken ct)
        {
            channels = await _channelDataProvider.GetChannelsAsync(command.Ids, ct).ConfigureAwait(false);

            if (channels.Count == 0) return;

            if (_repository != null)
            {
                var spaceIds = channels.Select(c => c.SpaceId).Distinct().ToList();
                var deletingIds = channels.Select(c => c.Id).ToList();

                await ProjectTriggerReferenceCleanup.EnsureChannelsNotReferencedAsync(
                    _repository, spaceIds, deletingIds, ct).ConfigureAwait(false);
            }

            await _channelDataProvider.DeleteChannelsAsync(channels, cancellationToken: ct).ConfigureAwait(false);
        }

        if (_repository != null && _genericDataProvider != null)
            await _genericDataProvider.ExecuteInTransactionAsync(DeleteChannelsCoreAsync, cancellationToken).ConfigureAwait(false);
        else
            await DeleteChannelsCoreAsync(cancellationToken).ConfigureAwait(false);

        return new ChannelDeletedEvent
        {
            Data = new DeleteChannelsResponseData
            {
                FailIds = command.Ids.Except(channels.Select(c => c.Id)).ToList()
            }
        };
    }

    public async Task<GetChannelsResponse> GetChannelsAsync(GetChannelsRequest request, CancellationToken cancellationToken)
    {
        var (count, data) = await _channelDataProvider.GetChannelPagingAsync(request.ProjectId, request.SpaceId, request.Keyword, request.PageIndex, request.PageSize, cancellationToken).ConfigureAwait(false);

        return new GetChannelsResponse
        {
            Data = new GetChannelsResponseData
            {
                Count = count, Channels = _mapper.Map<List<ChannelDto>>(data)
            }
        };
    }

    public async Task<ListChannelsResponse> ListChannelsAsync(ListChannelsRequest request, CancellationToken cancellationToken)
    {
        var page = await _channelDataProvider.GetChannelPageAsync(request.ProjectId, request.SpaceId!.Value, request.Keyword, request.Skip, request.Take, cancellationToken).ConfigureAwait(false);

        return new ListChannelsResponse { Data = new PagedResult<ChannelDto> { Items = _mapper.Map<List<ChannelDto>>(page.Items), TotalCount = page.TotalCount } };
    }

    public async Task<GetChannelResponse> GetChannelAsync(GetChannelRequest request, CancellationToken cancellationToken)
    {
        var channel = await _channelDataProvider.GetChannelByIdInSpaceAsync(request.Id, request.SpaceId!.Value, cancellationToken).ConfigureAwait(false) ?? throw new ChannelNotFoundException(request.Id);

        return new GetChannelResponse { Data = _mapper.Map<ChannelDto>(channel) };
    }

    // The canonical update names the channel it replaces; a legacy update names none and keeps adding the posted channel as it always has.
    private async Task<Channel> MapOntoStoredChannelAsync(int channelId, CreateOrUpdateChannelModel model, CancellationToken cancellationToken)
    {
        var channel = await _channelDataProvider.GetChannelByIdAsync(channelId, cancellationToken).ConfigureAwait(false) ?? throw new ChannelNotFoundException(channelId);

        await EnsureReferencesInSpaceAsync(_spaceReferences, channel.SpaceId, model, channel, cancellationToken).ConfigureAwait(false);

        return _mapper.Map(model, channel);
    }

    private async Task<Channel> MapNewChannelAsync(CreateOrUpdateChannelModel model, CancellationToken cancellationToken)
    {
        await EnsureReferencesInSpaceAsync(_spaceReferences, model?.SpaceId ?? 0, model, null, cancellationToken).ConfigureAwait(false);

        return _mapper.Map<Channel>(model);
    }

    /// <summary>
    /// A channel may reference only the project and lifecycle of its own space; what the stored channel already references keeps saving. The
    /// save runs it, and so does a plan's preview of the save, so both refuse the same references.
    /// </summary>
    public static async Task EnsureReferencesInSpaceAsync(ISpaceReferenceValidator spaceReferences, int spaceId, CreateOrUpdateChannelModel model, Channel stored, CancellationToken cancellationToken)
    {
        if (model == null) return;

        await spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.Project, Referenced(model.ProjectId), Referenced(stored?.ProjectId), cancellationToken).ConfigureAwait(false);
        await spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.Lifecycle, Referenced(model.LifecycleId), Referenced(stored?.LifecycleId), cancellationToken).ConfigureAwait(false);
    }

    // An id of zero or less is the absence of a reference (no lifecycle inherits the project's), not a reference to check.
    private static int[] Referenced(int? id) => id > 0 ? [id.Value] : [];
}
