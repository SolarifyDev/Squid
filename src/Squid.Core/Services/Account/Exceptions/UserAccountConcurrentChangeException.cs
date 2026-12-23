using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Account.Exceptions;

/// <summary>Another change to the same account was saved first, so this one was not.</summary>
public sealed class UserAccountConcurrentChangeException(int userId) : InvalidOperationException("This account was changed at the same time from somewhere else. Try again."), IResourceConflictException
{
    public int UserId { get; } = userId;
}
