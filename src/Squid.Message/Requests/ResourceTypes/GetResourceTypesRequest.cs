using Squid.Message.Attributes;
using Squid.Message.Models.ResourceTypes;
using Squid.Message.Response;

namespace Squid.Message.Requests.ResourceTypes;

/// <summary>
/// The resource type catalog of <see cref="Kind"/> (<c>accounts</c>, <c>feeds</c>), or only <see cref="Type"/> in it (its name or an alias,
/// compared ignoring case). No data for an unknown kind or type. Any signed-in caller, in no particular space.
/// </summary>
[MessageSummary("Describe the account or feed types: each type's fields, which are required and which are secret.")]
public class GetResourceTypesRequest : IRequest
{
    public string Kind { get; set; }

    public string Type { get; set; }
}

public class GetResourceTypesResponse : SquidResponse<ResourceTypeCatalogDto>
{
}
