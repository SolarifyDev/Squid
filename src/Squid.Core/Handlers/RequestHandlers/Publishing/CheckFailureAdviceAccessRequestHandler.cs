using Squid.Message.Requests.Publishing;

namespace Squid.Core.Handlers.RequestHandlers.Publishing;

/// <summary>Whoever gets here was let through by the permissions the message asks for, which is all it is for.</summary>
public class CheckFailureAdviceAccessRequestHandler : IRequestHandler<CheckFailureAdviceAccessRequest, CheckFailureAdviceAccessResponse>
{
    public Task<CheckFailureAdviceAccessResponse> Handle(IReceiveContext<CheckFailureAdviceAccessRequest> context, CancellationToken cancellationToken) => Task.FromResult(new CheckFailureAdviceAccessResponse());
}
