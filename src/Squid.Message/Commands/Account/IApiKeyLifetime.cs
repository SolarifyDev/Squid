namespace Squid.Message.Commands.Account;

/// <summary>When a key being created stops working: an explicit date, a number of days from now, or neither for a key that never expires.</summary>
public interface IApiKeyLifetime
{
    DateTimeOffset? ExpiresAt { get; }

    int? ExpiresInDays { get; }
}
