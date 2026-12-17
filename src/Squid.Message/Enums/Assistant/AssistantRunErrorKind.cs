using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Assistant;

/// <summary>Why a run failed, in words that are safe to show: never a key, never anything a provider answered. Stored by name in <c>assistant_run.error_kind</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AssistantRunErrorKind
{
    ModelUnauthorized = 0,
    ModelUnreachable = 1,
    ModelRateLimited = 2,
    ModelInvalidResponse = 3,
    ModelUnavailable = 4,
    LimitReached = 5,
    ToolRefused = 6,
    AssistantDisabled = 7,
    Internal = 8,
    AttemptsExhausted = 9,
    RunnerRevoked = 10,
    RunnerOffline = 11,
    HarnessNotSignedIn = 12,
    HarnessCrashed = 13,
    HarnessUnavailable = 14,
    HarnessLimitReached = 15,
    HarnessFailed = 16
}
