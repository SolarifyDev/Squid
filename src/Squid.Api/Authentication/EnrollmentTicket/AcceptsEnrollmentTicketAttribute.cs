using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Squid.Message.Constants;

namespace Squid.Api.Authentication.EnrollmentTicket;

/// <summary>
/// On an agent registration action: accepts a target enrollment ticket besides the schemes every action accepts (it adds the scheme to the
/// policy the controller's <c>[Authorize]</c> sets). Only the registrations a ticket can authorize carry it; a guard test pins exactly which.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AcceptsEnrollmentTicketAttribute : AuthorizeAttribute
{
    public AcceptsEnrollmentTicketAttribute()
    {
        AuthenticationSchemes = string.Join(',', JwtBearerDefaults.AuthenticationScheme, AuthenticationSchemeConstants.ApiKeyAuthenticationScheme, AuthenticationSchemeConstants.TargetEnrollmentTicketScheme);
    }
}
