using System.Text.RegularExpressions;
using Squid.Message.Enums;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>What is known about variables of a certain name, whatever the framework.</summary>
internal sealed record VariableNameRule(Regex Name, PackageVariableKind Kind, bool Secret, FindingConfidence Confidence);

/// <summary>The knowledge used to sort variables, as data: support for one more name, placeholder or harmless value is one more line here. Names are matched as <see cref="VariableName"/> writes them, without their build-time prefix.</summary>
internal static class VariableRules
{
    private const string Word = "(?:[a-z]{1,15}|[A-Z]{1,15}|[A-Z][a-z]{1,14})";

    // Three digits at most, at the end of a part: a longer mix is how services write an address that is itself the secret.
    private const string HostLabel = @"[A-Za-z]{1,20}\d{0,3}(?:-[A-Za-z]{0,20}\d{0,3}){0,3}";

    /// <summary>Prefixes with which a front-end build tool copies a variable into the files the browser gets.</summary>
    public static readonly string[] BuildTimePrefixes = ["NEXT_PUBLIC_", "NUXT_PUBLIC_", "EXPO_PUBLIC_", "REACT_APP_", "VUE_APP_", "GATSBY_", "VITE_", "PUBLIC_"];

    public static readonly string[] Dockerfiles = ["Dockerfile", "*/Dockerfile"];

    /// <summary>The first rule whose pattern matches the whole name applies. A provider's own secret (<c>STRIPE_SECRET_KEY</c>) must not match a random one, so those are listed by exact name.</summary>
    public static readonly VariableNameRule[] Names =
    [
        Rule("PORT|HTTP_PORT|SERVER_PORT|HOST|HOSTNAME|BIND_ADDRESS|LISTEN_HOST", PackageVariableKind.Platform),
        Rule("(PUBLIC|APP|SITE|BASE|NEXTAUTH|AUTH|WEB|FRONTEND)_(BASE_)?(URL|ORIGIN)", PackageVariableKind.Platform, confidence: FindingConfidence.Medium),
        Rule("NODE_ENV|APP_ENV|FLASK_ENV|RAILS_ENV|RACK_ENV|MIX_ENV|GIN_MODE|ASPNETCORE_ENVIRONMENT|DOTNET_ENVIRONMENT", PackageVariableKind.Platform),
        Rule("SECRET|SECRET_KEY|SECRET_KEY_BASE|APP_SECRET|SESSION_SECRET|SESSION_KEY|COOKIE_SECRET|CSRF_SECRET|AUTH_SECRET|NEXTAUTH_SECRET|BETTER_AUTH_SECRET|DJANGO_SECRET_KEY|FLASK_SECRET_KEY|JWT_SECRET|JWT_SECRET_KEY|JWT_(ACCESS|REFRESH)_SECRET", PackageVariableKind.RandomSecret, secret: true),
        Rule("CONNECTION_STRINGS?(_.+)?", PackageVariableKind.Service, secret: true),
        Rule("(DATABASE|DB|POSTGRES|POSTGRESQL|PG|MYSQL|MARIADB|MONGO|MONGODB|REDIS|VALKEY|RABBITMQ|AMQP)_(.*_)?(URL|URI|DSN|CONNECTION_STRING|PASSWORD|PASS|PWD)|PGPASSWORD|MONGO_?URI", PackageVariableKind.Service, secret: true),
        Rule(".*_(DATABASE|DB|POSTGRES|POSTGRESQL|MYSQL|MARIADB|MONGO|MONGODB|REDIS|VALKEY|RABBITMQ|AMQP)_(URL|URI|DSN)", PackageVariableKind.Service, secret: true, confidence: FindingConfidence.Medium),
        Rule("(DATABASE|DB|POSTGRES|POSTGRESQL|PG|MYSQL|MARIADB|MONGO|MONGODB|REDIS|VALKEY|RABBITMQ|AMQP)_.+|PG(HOST|PORT|USER|DATABASE)", PackageVariableKind.Service)
    ];

    /// <summary>A word of a name that says its value is a secret. The long ones count inside a word too, and the next ones at its end, for names written together (<c>SMTPPASSWORD</c>, <c>DBPASS</c>).</summary>
    public static readonly Regex SecretWord = Whole(".*(PASSWORD|PASSWD|PASSPHRASE|PASSCODE|SECRET|CREDENTIAL|APIKEY|WEBHOOK|CONNECTIONSTRING).*|.*(KEYS?|TOKENS?|PASS|PWD|DSN)|CREDS|PW|PINS?|OTP|HOOKS?|SALT|HASH|SEED|MNEMONIC|SIGNATURE|SAS|PAT|LICEN[SC]E|SERIAL");

    /// <summary>These say it only as the last word: <c>HTTP_AUTH</c> does, <c>AUTH_DOMAIN</c> and <c>JWT_ISSUER</c> do not.</summary>
    public static readonly Regex SecretLastWord = Whole("(.*_)?(AUTH|JWT|BEARER|CONNECTION_STRING|SERVICE_ACCOUNT(_JSON)?)");

    /// <summary>A word that makes a name about a secret's size or age rather than the secret, as in <c>TOKEN_TTL</c>, as long as the value is a number.</summary>
    public static readonly Regex MeasureWord = Whole("MAX|MIN|TTL|LENGTH|LEN|SIZE|COUNT|LIMIT|EXPIRY|EXPIRES?|EXPIRATION|LIFETIME|AGE|TIMEOUT|INTERVAL|ROUNDS|DAYS|HOURS|MINUTES|SECONDS|MS");

    /// <summary>Keys their provider means to be seen in a browser.</summary>
    public static readonly Regex PublicKeyName = Whole("(.*_)?(ANON|PUBLIC|PUBLISHABLE|SITE)_KEY");

    /// <summary>As <see cref="PublicKeyName"/>, with the keys that have an ordinary name and still are made to be seen: a Firebase or map key only says which project asks.</summary>
    public static readonly Regex MeantForBrowsers = Whole("(.*_)?(ANON|PUBLIC|PUBLISHABLE|SITE)_KEY|(.*_)?(FIREBASE|MAPS?|MAPBOX)_(.*_)?(KEY|APIKEY|TOKEN)");

    /// <summary>A word that takes back what <see cref="MeantForBrowsers"/> says: <c>FIREBASE_ADMIN_KEY</c> and <c>MAPBOX_SECRET_TOKEN</c> are for a server.</summary>
    public static readonly Regex ForServersWord = Whole(".*(PRIVATE|SECRET|ADMIN|SERVER|SERVICE).*");

    /// <summary>A value that is private whatever its name says. JSON written as base64 is how the key file of a service account is put into one line; a public token of that shape is known by its role before this is asked.</summary>
    public static readonly Regex NeverForBrowsers = Build("""^(sk|rk)[-_]|^sk\.eyJ|^(eyJ|ewo)|^sb_secret_|^whsec_|^(ghp|gho|ghs|github_pat|glpat|xox[abprs])[-_]|-----BEGIN [A-Z ]*PRIVATE KEY|://[^/\s:@]*:[^/\s@]+@""", RegexOptions.None);

    /// <summary>Example values that only show the shape of the real one.</summary>
    public static readonly Regex Placeholder = Anywhere("""^<.*>$|^\[.*\]$|^\{.*\}$|^[x*.\-_?]{2,}$|x{4,}|\*{3,}|\.{3}|(^|[^a-z])your([^a-z]|$)|your_?(api|app|key|secret|token|password|project|domain|url|name|id)|change_?-?_?(me|this|in)|replace|placeholder|(^|[^a-z])(todo|fixme|tbd|insert|dummy|fake)([^a-z]|$)|(^|[^a-z])example([^a-z]|$)|^(secret|password|token|key|none|null|undefined|value|string)$|^(sk|pk|rk)[-_](test|live)?[-_]?$""");

    /// <summary>A value that carries a credential even where the rest of it is a placeholder: a known token shape, a secret named inside it (a connection string, a query), or a user with a password.</summary>
    public static readonly Regex SecretValue = Anywhere("""^(sk|rk|whsec|ghp|gho|ghs|github_pat|glpat|xox[abprs]|AKIA|ASIA|AIza|SG\.|npg_|sbp_)[-_a-z0-9.]{6,}|^eyJ[a-z0-9_-]{10,}|-----BEGIN|://[^/\s:@]*:[^/\s@]+@|(^|[^a-z])([a-z0-9]+[-_. ])?(password|passwd|pwd|pass|secret|client_?secret|token|api_?key|key|accountkey|sharedaccesskey|sig|signature)\s*=\s*[^\s;&]""");

    public static readonly Regex Boolean = Whole("true|false|yes|no|on|off");

    public static readonly Regex Number = Whole("""-?\d{1,9}(\.\d{1,4})?\s?(ms|s|m|h|d|k|kb|mb|gb|%)?""");

    /// <summary>The only shapes of an example value that are kept, besides <see cref="Boolean"/> and <see cref="Number"/>. Any other is taken for a secret: asking a person once more costs less than showing one.</summary>
    public static readonly Regex[] HarmlessValues =
    [
        // One to three plain words: info, us-east, shop.orders. A random token has digits, mixed case or more letters.
        Case($"^{Word}([-_.]{Word}){{0,2}}\\z"),
        // A region: us-east-1.
        Case("""^[a-z]{2}-[a-z]{4,9}-\d\z"""),
        // A path of plain words: ./data/uploads.
        Case($"^\\.{{0,2}}(/{Word}){{0,5}}/?\\z"),
        // An address of plain words, versions and ports, without a query, a user or a path that could hold a token. With no scheme it needs a dot, as hunter2 is no address.
        Case($"^([a-z]{{2,8}}://{HostLabel}(\\.{HostLabel}){{0,5}}|{HostLabel}(\\.{HostLabel}){{1,5}}|([a-z]{{2,8}}://)?(localhost|\\d{{1,3}}(\\.\\d{{1,3}}){{3}}|\\[::1\\]))(:\\d{{1,5}})?(/({Word}|v\\d{{1,2}})){{0,5}}/?\\z")
    ];

    public static readonly Regex Localhost = Anywhere("""(^|[/@,\s])(localhost|127\.\d+\.\d+\.\d+|\[?::1\]?|0\.0\.0\.0)($|[:/,\s])""");

    private static VariableNameRule Rule(string names, PackageVariableKind kind, bool secret = false, FindingConfidence confidence = FindingConfidence.High) => new(Whole(names), kind, secret, confidence);

    private static Regex Whole(string pattern) => Build($"^(?:{pattern})\\z", RegexOptions.IgnoreCase);

    private static Regex Anywhere(string pattern) => Build(pattern, RegexOptions.IgnoreCase);

    private static Regex Case(string pattern) => Build(pattern, RegexOptions.None);

    // The text comes from a stranger's package. A pattern that took long would only cost this inspector its findings.
    private static Regex Build(string pattern, RegexOptions options) => new(pattern, options | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
