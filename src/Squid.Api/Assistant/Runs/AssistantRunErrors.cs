using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>What a failure of a run is called and said, for a person to read: a kind and one fixed sentence. Never the exception's own text, a key, or anything a provider answered.</summary>
public static class AssistantRunErrors
{
    public static RunFailure Of(Exception exception) => exception switch
    {
        AssistantRunFailureException known => new RunFailure(known.Kind, known.Message),
        ModelUnauthorizedException => new RunFailure(AssistantRunErrorKind.ModelUnauthorized, "The model provider refused the API key. An administrator needs to check the assistant's settings."),
        ModelConnectionLostException => new RunFailure(AssistantRunErrorKind.ModelUnreachable, "The connection to the model was lost while it was answering. Try again in a moment."),
        ModelStreamEndedEarlyException => new RunFailure(AssistantRunErrorKind.ModelUnreachable, "The connection to the model ended before it finished answering. Try again in a moment."),
        ModelUnreachableException => new RunFailure(AssistantRunErrorKind.ModelUnreachable, "The model provider could not be reached. Try again in a moment."),
        ModelRedirectedException => new RunFailure(AssistantRunErrorKind.ModelUnavailable, "The model endpoint redirected the request to another address, which the assistant does not follow. An administrator needs to set the final address in the assistant's settings."),
        ModelRateLimitedException => new RunFailure(AssistantRunErrorKind.ModelRateLimited, "The model provider is limiting requests. Try again in a moment."),
        ModelResponseInvalidException => new RunFailure(AssistantRunErrorKind.ModelInvalidResponse, "The model provider answered in a way the assistant could not read."),
        ModelCallException => new RunFailure(AssistantRunErrorKind.ModelUnavailable, "The model provider could not answer the request. An administrator needs to check the assistant's settings."),
        _ => new RunFailure(AssistantRunErrorKind.Internal, "The assistant stopped because of an error. Try again.")
    };
}

public sealed record RunFailure(AssistantRunErrorKind Kind, string Message);
