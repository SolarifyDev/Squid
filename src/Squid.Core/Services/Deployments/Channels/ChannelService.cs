using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Channels.Exceptions;
using Squid.Message.Commands.Deployments.Channel;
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

    public ChannelService(IMapper mapper, IChannelDataProvider channelDataProvider)
    {
        _mapper = mapper;
        _channelDataProvider = channelDataProvider;
    }
    
    public async Task<ChannelCreatedEvent> CreateChannelAsync(CreateChannelCommand command, CancellationToken cancellationToken)
    {
        var channel = _mapper.Map<Channel>(command.Channel);
        
        await _channelDataProvider.AddChannelAsync(channel, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ChannelCreatedEvent
        {
            Data = _mapper.Map<ChannelDto>(channel)
        };
    }

    public async Task<ChannelUpdatedEvent> UpdateChannelAsync(UpdateChannelCommand command, CancellationToken cancellationToken)
    {
        var channel = command.Id is { } id ? await MapOntoStoredChannelAsync(id, command.Channel, cancellationToken).ConfigureAwait(false) : _mapper.Map<Channel>(command.Channel);

        await _channelDataProvider.UpdateChannelAsync(channel, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ChannelUpdatedEvent
        {
            Data = _mapper.Map<ChannelDto>(channel)
        };
    }

    public async Task<ChannelDeletedEvent> DeleteChannelsAsync(DeleteChannelsCommand command, CancellationToken cancellationToken)
    {
        var channels = await _channelDataProvider.GetChannelsAsync(command.Ids, cancellationToken).ConfigureAwait(false);
        
        await _channelDataProvider.DeleteChannelsAsync(channels, cancellationToken: cancellationToken).ConfigureAwait(false);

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

        return _mapper.Map(model, channel);
    }
}
