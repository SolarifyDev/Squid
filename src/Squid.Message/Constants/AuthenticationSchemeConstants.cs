namespace Squid.Message.Constants;

public static class AuthenticationSchemeConstants
{
    public const string SelfAuthenticationScheme = "Self";
    public const string ApiKeyAuthenticationScheme = "ApiKey";

    /// <summary>The <c>AuthenticationType</c> JwtBearer stamps on the identity of an interactive JWT sign-in (the validation parameters leave it unset, so it is the library default); the only value that counts as a person's session.</summary>
    public const string JwtSessionAuthenticationType = "AuthenticationTypes.Federation";

    /// <summary>A one-time package upload ticket in the URL; accepted by the package upload endpoint only, never by the default policy.</summary>
    public const string PackageUploadTicketScheme = "PackageUploadTicket";

    /// <summary>A target enrollment ticket in <c>X-API-KEY</c>; accepted by the agent registration routes only, never by the default policy.</summary>
    public const string TargetEnrollmentTicketScheme = "TargetEnrollmentTicket";
}
