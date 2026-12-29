using System.Text.RegularExpressions;

namespace Squid.Core.Services.Security;

/// <summary>What the credentials of well-known services look like: prefixes and shapes that ids, hashes, versions and plan tokens never match, so a match is a secret for certain. <c>SecretRedactor</c> hides far more than these.</summary>
public static partial class PlainSecretPatterns
{
    private static readonly (string Kind, Regex Pattern)[] Patterns =
    [
        ("a Squid API key", SquidApiKey()),
        ("a private key", PrivateKey()),
        ("a JSON Web Token", Jwt()),
        ("an AWS access key", AwsAccessKey()),
        ("a GitHub token", GitHubToken()),
        ("a Slack token", SlackToken()),
        ("a Stripe secret key", StripeKey()),
        ("a Google API key", GoogleApiKey())
    ];

    /// <summary>What the text has in it that looks like a secret; null when nothing does.</summary>
    public static string KindOf(string text) => Patterns.FirstOrDefault(p => p.Pattern.IsMatch(text)).Kind;

    /// <summary>Every place in the text that looks like a secret.</summary>
    public static IEnumerable<Match> Find(string text) => Patterns.SelectMany(p => p.Pattern.Matches(text));

    [GeneratedRegex(@"\bAPI-[A-Z0-9]{26,}\b")]
    private static partial Regex SquidApiKey();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"\b(AKIA|ASIA)[A-Z0-9]{16}\b")]
    private static partial Regex AwsAccessKey();

    [GeneratedRegex(@"\b(gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,})\b")]
    private static partial Regex GitHubToken();

    [GeneratedRegex(@"\bxox[abposr]-[A-Za-z0-9-]{10,}")]
    private static partial Regex SlackToken();

    [GeneratedRegex(@"\b[sr]k_live_[A-Za-z0-9]{16,}\b")]
    private static partial Regex StripeKey();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z_-]{35}\b")]
    private static partial Regex GoogleApiKey();
}
