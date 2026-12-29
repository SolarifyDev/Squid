namespace Squid.Core.Services.Identity.Acting;

/// <summary>
/// Who asked for work that is done later, and with what: an API key by its id, or a web sign-in by the version of the account it was made with. No credential. Kept with the work, so that it can be done as that person for as
/// long as what they used then still stands (<see cref="IActingPersonRunner"/>).
/// </summary>
/// <param name="HasDecided">The work carries a decision only a person may take, and it was checked when they asked for the work that a person took it.</param>
public sealed record ActingPerson(int UserId, int SpaceId, int? ApiKeyId, int? SignInVersion, bool HasDecided = false);
