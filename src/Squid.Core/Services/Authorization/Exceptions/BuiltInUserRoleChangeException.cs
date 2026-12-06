using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>Thrown when a change is asked of a built-in user role, which never changes. An <see cref="InvalidOperationException"/> with the message legacy routes always answered; canonical routes answer 409.</summary>
public sealed class BuiltInUserRoleChangeException(string change) : InvalidOperationException($"Cannot {change} a built-in role"), IResourceConflictException
{
    public const string Modify = "modify";

    public const string Delete = "delete";
}
