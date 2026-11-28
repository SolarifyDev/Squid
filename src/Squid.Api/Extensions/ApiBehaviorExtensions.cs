using System.Net;
using Squid.Message.Response;

namespace Squid.Api.Extensions;

public static class ApiBehaviorExtensions
{
    public static IServiceCollection AddSquidApiBehavior(this IServiceCollection services)
    {
        services.Configure<ApiBehaviorOptions>(options =>
        {
            options.InvalidModelStateResponseFactory = context =>
            {
                var errors = context.ModelState.Values
                    .SelectMany(entry => entry.Errors)
                    .Select(error => string.IsNullOrWhiteSpace(error.ErrorMessage)
                        ? error.Exception?.Message
                        : error.ErrorMessage)
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .Distinct()
                    .ToList();

                var response = new SquidResponse
                {
                    Code = HttpStatusCode.BadRequest,
                    Msg = errors.Count == 0 ? "Request validation failed." : string.Join("; ", errors)
                };

                return new ObjectResult(response)
                {
                    StatusCode = (int)HttpStatusCode.BadRequest
                };
            };
        });

        return services;
    }
}
