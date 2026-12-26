namespace Squid.Message.Models.Idempotency;

/// <summary>Only a handler that can safely retry a returned failure may release its idempotency key.</summary>
public interface IRetryableIdempotentResponse
{
    bool CanRetry { get; }
}
