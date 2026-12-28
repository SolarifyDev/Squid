using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>Values that look private would become readable for everybody, and no person has said that they may.</summary>
public sealed class PublicValuesNotConfirmedException(IReadOnlyList<BuildPublicValue> values, string what) : InvalidOperationException($"{Sentence(values)} {what}")
{
    private const int MaxNamed = 20;

    public const string ErrorKind = "public_values_not_confirmed";

    /// <summary>The field of the publish commands the answer goes into.</summary>
    public const string Field = "confirmedPublicNames";

    public const string ByName = "If they may be public, a person has to confirm each by its name.";
    public const string OnlyAPerson = "Only a person can confirm that: signed in to Squid, or by approving the plan that names them. An API key or an AI agent cannot.";
    public const string InApps = "Publish this version from Apps: there a person can confirm that they may be public.";
    public const string NothingToKeepItWith = "This Squid has no encryption key, so it cannot keep a confirmation until a later step. Publish the version directly instead, or set the key first.";

    public IReadOnlyList<BuildPublicValue> Values { get; } = values;

    private static string Sentence(IReadOnlyList<BuildPublicValue> values) => $"The build puts these into files everybody can read, and they look private: {string.Join(", ", values.Take(MaxNamed).Select(v => $"{v.Name} ({v.File})"))}{(values.Count > MaxNamed ? $" and {values.Count - MaxNamed} more" : string.Empty)}.";
}
