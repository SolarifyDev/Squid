using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Message.Requests;

namespace Squid.Api.OpenApi;

/// <summary>The bounds and defaults of <see cref="PagedRequest.Skip"/> and <see cref="PagedRequest.Take"/>, written onto the schema of either.</summary>
public static class PagingSchema
{
    public const string SkipDescription = "How many matching items to leave out.";

    public static readonly string TakeDescription = $"How many items to return at most (default {PagedRequest.DefaultTake}, at most {PagedRequest.MaxTake}).";

    public static bool IsPagingMember(string name) => string.Equals(name, nameof(PagedRequest.Skip), StringComparison.OrdinalIgnoreCase) || string.Equals(name, nameof(PagedRequest.Take), StringComparison.OrdinalIgnoreCase);

    public static void Describe(string name, OpenApiSchema schema)
    {
        if (string.Equals(name, nameof(PagedRequest.Take), StringComparison.OrdinalIgnoreCase))
        {
            DescribeTake(schema);
            return;
        }

        DescribeSkip(schema);
    }

    private static void DescribeSkip(OpenApiSchema schema)
    {
        schema.Minimum = 0;
        schema.Default = new OpenApiInteger(0);
        schema.Description = SkipDescription;
    }

    private static void DescribeTake(OpenApiSchema schema)
    {
        schema.Minimum = 1;
        schema.Maximum = PagedRequest.MaxTake;
        schema.Default = new OpenApiInteger(PagedRequest.DefaultTake);
        schema.Description = TakeDescription;
    }
}
