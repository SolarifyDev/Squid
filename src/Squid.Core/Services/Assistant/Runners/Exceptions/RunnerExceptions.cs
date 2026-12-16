namespace Squid.Core.Services.Assistant.Runners.Exceptions;

/// <summary>The pairing code is wrong, was used, or expired. One answer for all three, so a guess learns nothing.</summary>
public sealed class RunnerPairingInvalidException() : InvalidOperationException("The pairing code is wrong, was already used, or has expired. Make a new one in Squid.")
{
    public const string ErrorKind = "RunnerPairingInvalid";
}

/// <summary>Too many wrong codes came from this address, or from everywhere, in a short time.</summary>
public sealed class RunnerPairingRateLimitedException() : InvalidOperationException("Too many wrong pairing codes were tried. Wait a few minutes.")
{
    public const string ErrorKind = "RunnerPairingRateLimited";
}

/// <summary>The computer was removed: its token no longer works anywhere.</summary>
public sealed class RunnerRevokedException() : InvalidOperationException("This computer was removed in Squid. It can no longer work; pair it again to use it.")
{
    public const string ErrorKind = "RunnerRevoked";
}

/// <summary>The runner token is missing, unknown, or does not belong to the runner protocol.</summary>
public sealed class RunnerTokenInvalidException() : InvalidOperationException("The runner token is not valid.")
{
    public const string ErrorKind = "RunnerTokenInvalid";
}

/// <summary>A call carried more text than one call or one run may.</summary>
public sealed class RunnerTextTooLongException(string reason) : InvalidOperationException($"The text is too long: {reason}.")
{
    public const string ErrorKind = "RunnerTextTooLong";
}

/// <summary>The computer is not one of the caller's, or is not there.</summary>
public sealed class RunnerNotFoundException(Guid runnerId) : InvalidOperationException($"Computer {runnerId} was not found.")
{
    public const string ErrorKind = "RunnerNotFound";

    public Guid RunnerId { get; } = runnerId;
}

/// <summary>An administrator switched "My computer" off.</summary>
public sealed class AssistantLocalEnginesDisabledException() : InvalidOperationException("An administrator switched off running the assistant on your own computer.")
{
    public const string ErrorKind = "AssistantLocalEnginesDisabled";
}

/// <summary>The engine a conversation asks for cannot be used: not a known kind, a computer or harness that is not the person's or not ready.</summary>
public sealed class AssistantEngineInvalidException(string reason) : InvalidOperationException($"The engine cannot be used: {reason}.")
{
    public const string ErrorKind = "AssistantEngineInvalid";
}

/// <summary>The run token is not one an attempt that still holds its run has: unknown, for an attempt that ended or was taken over, or its run is no longer allowed to work.</summary>
public sealed class AssistantRunTokenInvalidException() : InvalidOperationException("The run token is not valid: its attempt no longer holds the run.")
{
    public const string ErrorKind = "RunTokenInvalid";
}

/// <summary>The person already has the most computers paired that are allowed; removing one makes room.</summary>
public sealed class RunnerLimitReachedException(int limit) : InvalidOperationException($"You already have {limit} computers paired, the most allowed. Remove one you no longer use, then pair this one.")
{
    public const string ErrorKind = "RunnerLimitReached";

    public int Limit { get; } = limit;
}
