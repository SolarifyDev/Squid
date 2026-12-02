using Squid.Core.Services.TargetTags;
using Squid.Message.Models.Deployments.TargetTag;
using Squid.Message.Requests.TargetTag;
using Squid.Message.Response;

namespace Squid.Core.Handlers.RequestHandlers.TargetTags;

public class ListTargetTagsRequestHandler : IRequestHandler<ListTargetTagsRequest, ListTargetTagsResponse>
{
    private readonly IMapper _mapper;
    private readonly ITargetTagDataProvider _dataProvider;

    public ListTargetTagsRequestHandler(IMapper mapper, ITargetTagDataProvider dataProvider)
    {
        _mapper = mapper;
        _dataProvider = dataProvider;
    }

    public async Task<ListTargetTagsResponse> Handle(IReceiveContext<ListTargetTagsRequest> context, CancellationToken cancellationToken)
    {
        var page = await _dataProvider.GetSpacePageAsync(context.Message.SpaceId!.Value, context.Message.Skip, context.Message.Take, cancellationToken).ConfigureAwait(false);

        return new ListTargetTagsResponse { Data = new PagedResult<TargetTagDto> { Items = _mapper.Map<List<TargetTagDto>>(page.Items), TotalCount = page.TotalCount } };
    }
}
