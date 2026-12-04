namespace Squid.Message.Models.Plans;

/// <summary>
/// A <c>{"$secret": …}</c> value in an operation of a plan, by its JSON pointer in the operation (<c>/body/password</c>): <see cref="Source"/> is
/// <c>new</c> (ask the person for it), <c>generate</c> (the server makes one up) or the id of a secret slot; a new one carries the
/// <see cref="Label"/> and <see cref="Purpose"/> the person is shown.
/// </summary>
public sealed record PlanSecretSite(string Field, string Source, string Label, string Purpose);
