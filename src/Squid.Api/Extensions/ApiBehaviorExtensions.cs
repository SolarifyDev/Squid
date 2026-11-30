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

                var fieldErrors = context.ModelState
                    .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
                    .Select(entry => new SquidFieldError(
                        entry.Key,
                        entry.Value.Errors
                            .Select(error => string.IsNullOrWhiteSpace(error.ErrorMessage)
                                ? error.Exception?.Message
                                : error.ErrorMessage)
                            .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message))))
                    .Where(error => !string.IsNullOrWhiteSpace(error.Message))
                    .ToList();

                var response = new SquidResponse
                {
                    Code = HttpStatusCode.BadRequest,
                    Msg = errors.Count == 0 ? "Request validation failed." : string.Join("; ", errors),
                    FieldErrors = fieldErrors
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
