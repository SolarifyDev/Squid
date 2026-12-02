using Squid.Message.Contracts;

namespace Squid.Core.Services.Identity;

public static class UserScopedTarget
{
    /// <summary>The user an <see cref="IUserScoped"/> message is about: the one it names, or the caller when it names no one.</summary>
    public static int TargetUserId(this IUserScoped message, ICurrentUser caller) => message.UserId ?? caller.Id!.Value;
}
