using System.Text.RegularExpressions;
using Squid.Message.Enums;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>What is known about variables of a certain name, whatever the framework.</summary>
internal sealed record VariableNameRule(Regex Name, PackageVariableKind Kind, bool Secret, FindingConfidence Confidence);

/// <summary>The knowledge used to sort variables, as data: support for one more name or placeholder is one more line here. Names are matched without their build-time prefix.</summary>
internal static class VariableRules
{
    /// <summary>Prefixes with which a front-end build tool copies a variable into the files the browser gets.</summary>
    public static readonly string[] BuildTimePrefixes = ["NEXT_PUBLIC_", "NUXT_PUBLIC_", "EXPO_PUBLIC_", "REACT_APP_", "VUE_APP_", "GATSBY_", "VITE_", "PUBLIC_"];

    /// <summary>The first rule whose pattern matches the whole name applies. A provider's own secret (<c>STRIPE_SECRET_KEY</c>) must not match a random one, so those are listed by exact name.</summary>
    public static readonly VariableNameRule[] Names =
    [
        Rule("PORT|HTTP_PORT|SERVER_PORT|HOST|HOSTNAME|BIND_ADDRESS|LISTEN_HOST", PackageVariableKind.Platform),
        Rule("(PUBLIC|APP|SITE|BASE|NEXTAUTH|AUTH|WEB|FRONTEND)_(BASE_)?(URL|ORIGIN)", PackageVariableKind.Platform, confidence: FindingConfidence.Medium),
        Rule("NODE_ENV|APP_ENV|FLASK_ENV|RAILS_ENV|RACK_ENV|MIX_ENV|GIN_MODE|ASPNETCORE_ENVIRONMENT|DOTNET_ENVIRONMENT", PackageVariableKind.Platform),
        Rule("SECRET|SECRET_KEY|SECRET_KEY_BASE|APP_SECRET|SESSION_SECRET|SESSION_KEY|COOKIE_SECRET|CSRF_SECRET|AUTH_SECRET|NEXTAUTH_SECRET|BETTER_AUTH_SECRET|DJANGO_SECRET_KEY|FLASK_SECRET_KEY|JWT_SECRET|JWT_SECRET_KEY|JWT_(ACCESS|REFRESH)_SECRET", PackageVariableKind.RandomSecret, secret: true),
        Rule("(DATABASE|DB|POSTGRES|POSTGRESQL|PG|MYSQL|MARIADB|MONGO|MONGODB|REDIS|VALKEY|RABBITMQ|AMQP)_(.*_)?(URL|URI|DSN|CONNECTION_STRING|PASSWORD|PASS|PWD)|PGPASSWORD|MONGO_?URI", PackageVariableKind.Service, secret: true),
        Rule(".*_(DATABASE|DB|POSTGRES|POSTGRESQL|MYSQL|MARIADB|MONGO|MONGODB|REDIS|VALKEY|RABBITMQ|AMQP)_(URL|URI|DSN)", PackageVariableKind.Service, secret: true, confidence: FindingConfidence.Medium),
        Rule("(DATABASE|DB|POSTGRES|POSTGRESQL|PG|MYSQL|MARIADB|MONGO|MONGODB|REDIS|VALKEY|RABBITMQ|AMQP)_.+|PG(HOST|PORT|USER|DATABASE)", PackageVariableKind.Service)
    ];

    /// <summary>A name that ends in one of the first words, or has one of the last ones anywhere, holds a secret. For the first the ending decides, so <c>TOKEN_TTL</c> and <c>PASSWORD_MIN_LENGTH</c> do not.</summary>
    public static readonly Regex SecretName = Whole("(.*_)?(KEY|KEYS|APIKEY|TOKEN|PASSWORD|PASSWD|PASSPHRASE|PASS|PWD|DSN|WEBHOOK_URL|CONNECTION_STRING|ACCESS_KEY_ID|SERVICE_ACCOUNT)(_(PROD|DEV|TEST|LIVE|BASE64|B64|JSON|\\d+))?|(.*_)?(SECRETS?|CREDENTIALS?|PRIVATE_KEY)(_.*)?");

    /// <summary>Keys their provider means to be seen in a browser.</summary>
    public static readonly Regex PublicKeyName = Whole("(.*_)?(ANON|PUBLIC|PUBLISHABLE|SITE)_KEY");

    /// <summary>Example values that only show the shape of the real one.</summary>
    public static readonly Regex Placeholder = Anywhere("""^<.*>$|^\[.*\]$|^\{.*\}$|^[x*.\-_?]{2,}$|x{4,}|\*{3,}|\.{3}|(^|[^a-z])your([^a-z]|$)|your_?(api|app|key|secret|token|password|project|domain|url|name|id)|change_?-?_?(me|this|in)|replace|placeholder|(^|[^a-z])(todo|fixme|tbd|insert|dummy|fake)([^a-z]|$)|(^|[^a-z])example([^a-z]|$)|^(secret|password|token|key|none|null|undefined|value|string)$|^(sk|pk|rk)[-_](test|live)?[-_]?$""");

    /// <summary>A value that looks like a real credential whatever its name says: a known token shape, a URL with a password in it, or a long run of letters and digits.</summary>
    public static readonly Regex SecretValue = Case("""^(sk|rk|whsec|ghp|gho|ghs|github_pat|glpat|xox[abprs]|AKIA|ASIA|AIza|SG\.|npg_|sbp_)[-_A-Za-z0-9.]{6,}|^eyJ[A-Za-z0-9_-]{10,}|-----BEGIN|://[^/\s:@]*:[^/\s@]+@|^(?=.*[0-9])(?=.*[A-Za-z])[A-Za-z0-9+/_=\-]{32,}$""");

    public static readonly Regex Localhost = Anywhere("""(^|[/@,\s])(localhost|127\.\d+\.\d+\.\d+|\[?::1\]?|0\.0\.0\.0)($|[:/,\s])""");

    /// <summary>A value put together from other variables or commands, or one a deployment would read as its own expression: not a value that can be used as it stands.</summary>
    public static readonly Regex Expression = Case("""\$\{|\$\(|\$[A-Za-z_]|#\{|`""");

    private static VariableNameRule Rule(string names, PackageVariableKind kind, bool secret = false, FindingConfidence confidence = FindingConfidence.High) => new(Whole(names), kind, secret, confidence);

    private static Regex Whole(string pattern) => Build($"^(?:{pattern})\\z", RegexOptions.IgnoreCase);

    private static Regex Anywhere(string pattern) => Build(pattern, RegexOptions.IgnoreCase);

    private static Regex Case(string pattern) => Build(pattern, RegexOptions.None);

    // The text comes from a stranger's package. A pattern that took long would only cost this inspector its findings.
    private static Regex Build(string pattern, RegexOptions options) => new(pattern, options | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
