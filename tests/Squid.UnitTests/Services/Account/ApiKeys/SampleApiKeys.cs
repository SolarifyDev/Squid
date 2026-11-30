using System.Linq;
using Squid.Core.Services.Account.ApiKeys;

namespace Squid.UnitTests.Services.Account.ApiKeys;

/// <summary>
/// Sample keys in the current format, composed at runtime. A full-length key literal in source matches GitHub's secret-scanning pattern for
/// Octopus API keys and blocks the push; <c>NoFullLengthApiKeyLiteralTests</c> keeps it that way.
/// </summary>
public static class SampleApiKeys
{
    public const string HintBody = "H0G4";

    /// <summary>A fixed, well-formed key: <c>API-H0G4</c> followed by the alphabet in order.</summary>
    public static readonly string Current = ApiKeyMaterial.Prefix + HintBody + string.Concat(Enumerable.Range(0, ApiKeyMaterial.RandomLength - HintBody.Length).Select(i => ApiKeyMaterial.Alphabet[i % ApiKeyMaterial.Alphabet.Length]));

    public static readonly string CurrentHint = ApiKeyMaterial.Prefix + HintBody;
}
