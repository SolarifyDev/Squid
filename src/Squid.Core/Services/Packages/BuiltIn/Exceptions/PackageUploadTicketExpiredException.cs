namespace Squid.Core.Services.Packages.BuiltIn.Exceptions;

/// <summary>The upload ticket was valid but its lifetime is over; nothing was stored. The cure is a new ticket.</summary>
public sealed class PackageUploadTicketExpiredException(DateTimeOffset expiredAt) : InvalidOperationException($"The upload ticket expired at {expiredAt:O}; ask for a new one")
{
    public const string ErrorKind = "UploadTicketExpired";

    public DateTimeOffset ExpiredAt { get; } = expiredAt;
}
