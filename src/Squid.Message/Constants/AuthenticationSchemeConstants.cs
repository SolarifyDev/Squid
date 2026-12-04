namespace Squid.Message.Constants;

public static class AuthenticationSchemeConstants
{
    public const string SelfAuthenticationScheme = "Self";
    public const string ApiKeyAuthenticationScheme = "ApiKey";

    /// <summary>A one-time package upload ticket in the URL; accepted by the package upload endpoint only, never by the default policy.</summary>
    public const string PackageUploadTicketScheme = "PackageUploadTicket";
}
