using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Identity;
using Squid.Message.Requests.Authentication;

namespace Squid.Core.Handlers.RequestHandlers.Authentication;

public class GetAuthenticationSettingsRequestHandler(
    IAuthenticationSettingsService service,
    ICurrentUser currentUser) : IRequestHandler<GetAuthenticationSettingsRequest, GetAuthenticationSettingsResponse>
{
    public async Task<GetAuthenticationSettingsResponse> Handle(IReceiveContext<GetAuthenticationSettingsRequest> context, CancellationToken cancellationToken)
    {
        var settings = await service.GetAsync(currentUser.Id ?? 0, cancellationToken).ConfigureAwait(false);

        return new GetAuthenticationSettingsResponse { Data = settings };
    }
}
