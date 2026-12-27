namespace Squid.Message.Constants;

public static class AuthenticationSchemeConstants
{
    public const string SelfAuthenticationScheme = "Self";
    public const string ApiKeyAuthenticationScheme = "ApiKey";

    /// <summary>The <c>AuthenticationType</c> Squid stamps on the identity of the interactive JWT sign-in, and on that scheme only; the only value that counts as a person's session. Any other scheme, including another JwtBearer one (which would get the library default), carries a different type and is never a session.</summary>
    public const string JwtSessionAuthenticationType = "SquidJwtSession";

    /// <summary>The <c>AuthenticationType</c> of the identity the server builds for the in-product assistant to run a tool as a user; never a session (<see cref="JwtSessionAuthenticationType"/>), and no scheme issues it from a request.</summary>
    public const string AssistantAuthenticationType = "SquidAssistant";

    /// <summary>The <c>AuthenticationType</c> of the identity the server builds to finish work a person asked for on a web sign-in that still stands; never a session (<see cref="JwtSessionAuthenticationType"/>), and no scheme issues it from a request.</summary>
    public const string ActingPersonAuthenticationType = "SquidActingPerson";

    /// <summary>A one-time package upload ticket in the URL; accepted by the package upload endpoint only, never by the default policy.</summary>
    public const string PackageUploadTicketScheme = "PackageUploadTicket";

    /// <summary>A target enrollment ticket in <c>X-API-KEY</c>; accepted by the agent registration routes only, never by the default policy.</summary>
    public const string TargetEnrollmentTicketScheme = "TargetEnrollmentTicket";

    /// <summary>A paired computer's runner token in <c>X-Squid-Runner-Token</c>; accepted by the runner protocol (<c>assistant-runners/me/**</c>) only, never by the default policy.</summary>
    public const string AssistantRunnerTokenScheme = "AssistantRunnerToken";

    /// <summary>The token a harness calls <c>/mcp</c> with for one attempt of one assistant run, in <c>X-Squid-Run-Token</c>; accepted by <c>/mcp</c> only, never by the default policy.</summary>
    public const string AssistantRunTokenScheme = "AssistantRunToken";
}
