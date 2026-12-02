namespace Squid.Message.Contracts;

/// <summary>
/// A message about one user's own resources. <see cref="UserId"/> names that user; null means the caller. A permission declared with
/// <c>[RequiresPermission(..., UnlessSelf = true)]</c> on such a message is only required when it names someone other than the caller.
/// </summary>
public interface IUserScoped
{
    int? UserId { get; set; }
}

public static class UserScopedExtensions
{
    /// <summary>Points <paramref name="message"/> at the caller, whatever the query string or body named: what a <c>.../me/...</c> route means.</summary>
    public static T ForCaller<T>(this T message) where T : IUserScoped
    {
        message.UserId = null;

        return message;
    }
}
