namespace Squid.Message.Models.Secrets;

/// <summary>The caller who asks for a secret slot, or uses one: a person, and the API key they call with (0 for a signed-in session).</summary>
public sealed record SecretSlotCaller(int UserId, int ApiKeyId);
