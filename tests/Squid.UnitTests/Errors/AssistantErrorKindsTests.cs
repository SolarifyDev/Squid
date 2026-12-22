using System.Linq;
using System.Net;
using Squid.Api.Errors;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Enums.Assistant;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Core.Services.Assistant.Writes.Exceptions;

namespace Squid.UnitTests.Errors;

/// <summary>
/// The error kinds of the assistant's HTTP errors are a contract with the web client, which switches on them instead of matching message text: a rename breaks the client silently,
/// so each literal is pinned here, together with the status and the envelope that carries it.
/// </summary>
public class AssistantErrorKindsTests
{
    public static TheoryData<Exception, string, HttpStatusCode> Cases() => new()
    {
        { new AssistantNotEnabledException(), "AssistantNotEnabled", HttpStatusCode.Conflict },
        { new AssistantRunActiveException(Guid.NewGuid()), "AssistantRunActive", HttpStatusCode.Conflict },
        { new AssistantTooManyRunsException(10), "AssistantTooManyRuns", HttpStatusCode.TooManyRequests },
        { new AssistantSpaceDisabledException(1), "AssistantSpaceDisabled", HttpStatusCode.Forbidden },
        { new AssistantSpaceNotAccessibleException(1), "AssistantSpaceNotAccessible", HttpStatusCode.Forbidden },
        { new AssistantSpaceRequiredException(), "AssistantSpaceRequired", HttpStatusCode.BadRequest },
        { new AssistantConversationNotFoundException(Guid.NewGuid()), "AssistantConversationNotFound", HttpStatusCode.NotFound },
        { new AssistantRunNotFoundException(Guid.NewGuid()), "AssistantRunNotFound", HttpStatusCode.NotFound },
        { new AssistantMessageInvalidException("it is empty"), "AssistantMessageInvalid", HttpStatusCode.BadRequest },
        { new AssistantModelFormatNotFoundException("x"), "AssistantModelFormatNotFound", HttpStatusCode.BadRequest },
        { new AssistantModelSettingsInvalidException(["p"]), "AssistantModelSettingsInvalid", HttpStatusCode.BadRequest },
        { new AssistantModelKeyNeedsReentryException(), "AssistantModelKeyNeedsReentry", HttpStatusCode.BadRequest },
        { new AssistantModelNotTestedException(), "AssistantModelNotTested", HttpStatusCode.Conflict },
        { new AssistantModelSettingsConcurrentChangeException(), "AssistantModelSettingsConcurrentChange", HttpStatusCode.Conflict },
        { new AssistantOperationNotAllowedException("Project_CreateProject"), "AssistantOperationNotAllowed", HttpStatusCode.Forbidden },
        { new AssistantProtectedEnvironmentException("Deployment_CreateDeployment", "Production"), "AssistantProtectedEnvironment", HttpStatusCode.Forbidden },
        { new Squid.Core.Services.AiAgents.Exceptions.InteractiveSessionRequiredException("assistant"), "InteractiveSessionRequired", HttpStatusCode.Forbidden },
        { new RunnerPairingInvalidException(), "RunnerPairingInvalid", HttpStatusCode.Unauthorized },
        { new RunnerPairingRateLimitedException(), "RunnerPairingRateLimited", HttpStatusCode.TooManyRequests },
        { new RunnerRevokedException(), "RunnerRevoked", HttpStatusCode.Unauthorized },
        { new RunnerTokenInvalidException(), "RunnerTokenInvalid", HttpStatusCode.Unauthorized },
        { new AssistantRunTokenInvalidException(), "RunTokenInvalid", HttpStatusCode.Unauthorized },
        { new RunnerTextTooLongException("one call"), "RunnerTextTooLong", HttpStatusCode.RequestEntityTooLarge },
        { new RunnerNotFoundException(Guid.NewGuid()), "RunnerNotFound", HttpStatusCode.NotFound },
        { new RunnerLimitReachedException(20), "RunnerLimitReached", HttpStatusCode.Conflict },
        { new AssistantLocalEnginesDisabledException(), "AssistantLocalEnginesDisabled", HttpStatusCode.Conflict },
        { new AssistantEngineInvalidException("not yours"), "AssistantEngineInvalid", HttpStatusCode.BadRequest }
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void EachAssistantError_AnswersItsStatus_AndItsStableKind(Exception exception, string kind, HttpStatusCode status)
    {
        var response = SquidErrorResponses.From(exception);

        response.ErrorKind.ShouldBe(kind);
        response.Code.ShouldBe(status);
    }

    [Fact]
    public void TheKindLiterals_ArePinned()
    {
        AssistantNotEnabledException.ErrorKind.ShouldBe("AssistantNotEnabled");
        AssistantRunActiveException.ErrorKind.ShouldBe("AssistantRunActive");
        AssistantTooManyRunsException.ErrorKind.ShouldBe("AssistantTooManyRuns");
        AssistantSpaceDisabledException.ErrorKind.ShouldBe("AssistantSpaceDisabled");
        AssistantSpaceNotAccessibleException.ErrorKind.ShouldBe("AssistantSpaceNotAccessible");
        AssistantSpaceRequiredException.ErrorKind.ShouldBe("AssistantSpaceRequired");
        AssistantConversationNotFoundException.ErrorKind.ShouldBe("AssistantConversationNotFound");
        AssistantRunNotFoundException.ErrorKind.ShouldBe("AssistantRunNotFound");
        AssistantMessageInvalidException.ErrorKind.ShouldBe("AssistantMessageInvalid");
        AssistantModelFormatNotFoundException.ErrorKind.ShouldBe("AssistantModelFormatNotFound");
        AssistantModelSettingsInvalidException.ErrorKind.ShouldBe("AssistantModelSettingsInvalid");
        AssistantModelKeyNeedsReentryException.ErrorKind.ShouldBe("AssistantModelKeyNeedsReentry");
        AssistantModelNotTestedException.ErrorKind.ShouldBe("AssistantModelNotTested");
        AssistantModelSettingsConcurrentChangeException.ErrorKind.ShouldBe("AssistantModelSettingsConcurrentChange");
        AssistantOperationNotAllowedException.ErrorKind.ShouldBe("AssistantOperationNotAllowed");
        AssistantProtectedEnvironmentException.ErrorKind.ShouldBe("AssistantProtectedEnvironment");
        Squid.Core.Services.AiAgents.Exceptions.InteractiveSessionRequiredException.ErrorKind.ShouldBe("InteractiveSessionRequired");
        RunnerPairingInvalidException.ErrorKind.ShouldBe("RunnerPairingInvalid");
        RunnerPairingRateLimitedException.ErrorKind.ShouldBe("RunnerPairingRateLimited");
        RunnerRevokedException.ErrorKind.ShouldBe("RunnerRevoked");
        RunnerTokenInvalidException.ErrorKind.ShouldBe("RunnerTokenInvalid");
        AssistantRunTokenInvalidException.ErrorKind.ShouldBe("RunTokenInvalid");
        RunnerTextTooLongException.ErrorKind.ShouldBe("RunnerTextTooLong");
        RunnerNotFoundException.ErrorKind.ShouldBe("RunnerNotFound");
        RunnerLimitReachedException.ErrorKind.ShouldBe("RunnerLimitReached");
        AssistantLocalEnginesDisabledException.ErrorKind.ShouldBe("AssistantLocalEnginesDisabled");
        AssistantEngineInvalidException.ErrorKind.ShouldBe("AssistantEngineInvalid");
    }

    [Fact]
    public void EveryAssistantExceptionThatDeclaresAKind_IsMappedToIt()
    {
        var declared = typeof(AssistantNotEnabledException).Assembly.GetTypes().Where(t => t.Namespace?.StartsWith("Squid.Core.Services.Assistant") == true && typeof(Exception).IsAssignableFrom(t) && t.GetField("ErrorKind") != null).Select(t => t.Name).Order().ToList();
        var mapped = Cases().Select(c => c[0].GetType().Name).Where(n => n.StartsWith("Assistant") || n.StartsWith("Runner")).Order().ToList();

        declared.ShouldBe(mapped);
    }

    // A run's failure kinds are stored by name in assistant_run.error_kind and sent in run.failed events: the web client switches on them.
    [Fact]
    public void TheRunFailureKinds_AreStoredByName_AndPinned()
    {
        Enum.GetNames<AssistantRunErrorKind>().ShouldBe(["ModelUnauthorized", "ModelUnreachable", "ModelRateLimited", "ModelInvalidResponse", "ModelUnavailable", "LimitReached", "ToolRefused", "AssistantDisabled", "Internal", "AttemptsExhausted", "RunnerRevoked", "RunnerOffline", "HarnessNotSignedIn", "HarnessCrashed", "HarnessUnavailable", "HarnessLimitReached", "HarnessFailed"]);
        ((int)AssistantRunErrorKind.AttemptsExhausted).ShouldBe(9);
        ((int)AssistantRunErrorKind.RunnerRevoked).ShouldBe(10);
        ((int)AssistantRunErrorKind.RunnerOffline).ShouldBe(11);
        ((int)AssistantRunErrorKind.HarnessFailed).ShouldBe(16);
        AssistantRunStore.MaxTakeovers.ShouldBe(3);
    }
}
