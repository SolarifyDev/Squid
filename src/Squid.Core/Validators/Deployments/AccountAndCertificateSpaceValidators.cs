using FluentValidation;
using Squid.Message.Requests.Deployments.Account;
using Squid.Message.Requests.Deployments.Certificate;

namespace Squid.Core.Validators.Deployments;

/// <summary>A canonical account or certificate read is always about one space: without one it is refused, never widened to all spaces.</summary>
public class ListDeploymentAccountsRequestValidator : FluentMessageValidator<ListDeploymentAccountsRequest>
{
    public ListDeploymentAccountsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetDeploymentAccountRequestValidator : FluentMessageValidator<GetDeploymentAccountRequest>
{
    public GetDeploymentAccountRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class ListCertificatesRequestValidator : FluentMessageValidator<ListCertificatesRequest>
{
    public ListCertificatesRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetCertificateRequestValidator : FluentMessageValidator<GetCertificateRequest>
{
    public GetCertificateRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}
