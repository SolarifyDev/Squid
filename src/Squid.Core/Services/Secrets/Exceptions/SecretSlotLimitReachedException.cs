namespace Squid.Core.Services.Secrets.Exceptions;

/// <summary>The person already has as many secret slots waiting to be filled as one may; nothing new is asked for until some are filled or expire.</summary>
public sealed class SecretSlotLimitReachedException(int limit) : InvalidOperationException($"You already have {limit} secrets waiting to be entered; enter or let them expire before asking for more")
{
    public const string ErrorKind = "SecretSlotLimitReached";

    public int Limit { get; } = limit;
}
