using System.Text.RegularExpressions;

namespace Squid.Core.Services.Security.Redaction;

/// <summary>What gives itself away as a secret, whatever it is called.</summary>
public sealed partial class SecretRedactor
{
    private const int RandomWindow = 20;
    private const int MinHexLength = 32;
    private const int MaxWordLength = 28;

    // A key without its end goes on to the end of the file. PuTTY's key file has no such lines.
    private static readonly Regex KeyBlock = Pattern(@"-{4,5} ?BEGIN (?<kind>[^\r\n-]{1,60}?) ?-{4,5}[\s\S]*?(?:-{4,5} ?END \k<kind> ?-{4,5}|\z)|PuTTY-User-Key-File[\s\S]*");

    // Looser than PlainSecretPatterns: the first half of a token is enough.
    private static readonly Regex TokenStart = Pattern(@"(?<![A-Za-z0-9])(?:(?:sk|rk|pk|whsec|gh[pousr]|github_pat|glpat|xox[a-z]|npg|sbp|sb_secret|npm|hf|shp[a-z]{2}|dop_v1|doo_v1|dapi|vercel|figd|pat|ntn|lin_api)[-_][A-Za-z0-9_\-]{6,}|(?:AKIA|ASIA)[A-Z0-9]{4,}|AIza[A-Za-z0-9_\-]{6,}|SG\.[A-Za-z0-9_\-.]{6,}|API-[A-Z0-9]{8,}|AGE-SECRET-KEY-[A-Z0-9]+|(?:eyJ|ewo)[A-Za-z0-9_\-]{8,}(?:\.[A-Za-z0-9_\-]*)*)");

    private static readonly Regex UrlCredentials = Pattern(@"(?<=:?//)(?:[^\s""'`<>/@]+|[^\s""'`<>/:@]*:[^\s""'`<>]*)(?=@)");

    private static readonly Regex SignInHeader = Pattern(@"\b(?:Bearer|Basic|Digest)[ \t]+(?<value>[^\s""'`]{6,})", RegexOptions.IgnoreCase);

    // app:x@tcp(db:3306), app:x@host, app:x@/shop. Not npm:left-pad@latest, me:3000/@vite or an image with its hash.
    private static readonly Regex UserAndPassword = Pattern(@"(?<![\w/@:.\-])(?!(?:npm|mailto|file|link|portal|patch|workspace|docker-image|git|github|https?):)[\w.\-+%]{1,64}:(?!//|\d{1,5}/)(?<value>[^\s""'`<>]{1,200})(?=@(?!sha\d+:)(?:[A-Za-z\[(]|\d{1,3}(?:\.\d{1,3}){3}|/[\w\-]*(?:[?\s""'`]|\z)))");

    private static readonly Regex HookAddress = Pattern(@"(?<=hooks\.slack\.com/|discord(?:app)?\.com/api/webhooks/|api\.telegram\.org/bot)[^\s""'`<>]+", RegexOptions.IgnoreCase);

    private static readonly Regex Uuid = Pattern(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}(?![0-9A-Fa-f])");

    // An equals sign only ends one. A name and its value are looked at together as well (HideRandomPairs).
    private static readonly Regex Candidate = Pattern(@"(?<![A-Za-z0-9+/_\-])(?>[A-Za-z0-9+/_\-]+)(?:={1,2}(?![A-Za-z0-9+/_=\-]))?");

    private static readonly Regex Pair = Pattern(@"(?<![A-Za-z0-9+/_=\-])(?>(?<name>[A-Za-z0-9+/_\-]*)=(?<value>[A-Za-z0-9+/_=\-]*))");

    // HealthCheckPort, ASPNETCORE_HTTP_PORTS, -DskipTests
    private static readonly Regex WordsOnly = Pattern(@"^(?>(?:[A-Z]*[a-z]{3,}|[A-Z]{2,}|[_\-])*)\z");
    private static readonly Regex NumberOrWord = Pattern(@"^(?:\d{1,9}|[A-Za-z]?[a-z]*|[A-Z]+)\z");

    private static readonly Regex RestOfWrapped = Pattern(@"\G[ \t]*\\?\r?\n[ \t]*(?<value>[A-Za-z0-9+/=_\-]+)[ \t]*\\?(?=\r?\n|\z)");

    private readonly HashSet<int> _wrappedFrom = new();

    private void HideShapes()
    {
        foreach (var match in Each(KeyBlock)) Hide(match.Index, match.Index + match.Length);

        foreach (var match in PlainSecretPatterns.Find(_text))
        {
            Check();
            HideWithRest(match.Index, match.Index + match.Length);
        }

        foreach (var pattern in new[] { TokenStart, UrlCredentials, HookAddress, Uuid })
            foreach (var match in Each(pattern)) HideWithRest(match.Index, match.Index + match.Length);

        foreach (var pattern in new[] { SignInHeader, UserAndPassword })
            foreach (var match in Each(pattern)) HideWithRest(match.Groups["value"].Index, match.Groups["value"].Index + match.Groups["value"].Length);

        foreach (var match in Each(Candidate))
            if (LooksRandom(match.Value)) HideWithRest(match.Index, match.Index + match.Length);

        HideRandomPairs();
    }

    // Behind a name, a value too short to look random alone is hidden when the two together do. HealthCheckPort=8080 does as well, so what is plainly words, or a number, stays.
    private void HideRandomPairs()
    {
        foreach (var match in Each(Pair))
        {
            var (name, value) = (match.Groups["name"], match.Groups["value"]);
            var isNamePlain = WordsOnly.IsMatch(name.Value);

            if (!LooksRandom(match.Value) || isNamePlain && NumberOrWord.IsMatch(value.Value)) continue;

            HideWithRest(isNamePlain ? value.Index : match.Index, match.Index + match.Length);
        }
    }

    // Long ones are written over several lines: as text that is joined ("abc" + "def"), or wrapped, where the last line is too short to give itself away.
    private void HideWithRest(int start, int end)
    {
        Hide(start, end);

        if (end < _text.Length && IsQuote(_text[end])) HideJoined(end + 1);
        else HideWrapped(end);
    }

    private void HideWrapped(int end)
    {
        // Where another one was followed from already, the rest is hidden: a file of nothing but such lines is gone over once.
        while (_wrappedFrom.Add(end) && RestOfWrapped.Match(_text, end) is { Success: true } next && next.Groups["value"] is var rest && !rest.Value.All(c => char.IsAsciiLetterLower(c) || c == '-'))
        {
            Check();
            Hide(rest.Index, rest.Index + rest.Length);
            end = next.Index + next.Length;
        }
    }

    private static bool LooksRandom(string token)
    {
        if (token.Length < RandomWindow) return false;
        if (token.Split('/', '-', '_', '+', '=').Any(part => part.Length >= MinHexLength && part.All(char.IsAsciiHexDigit) || part.Length >= MaxWordLength && part.All(char.IsAsciiLetter))) return true;

        var characters = token.Where(char.IsAsciiLetterOrDigit).ToArray();

        return Enumerable.Range(0, Math.Max(0, characters.Length - RandomWindow + 1)).Any(i => IsMixed(characters.AsSpan(i, RandomWindow)));
    }

    // In words, small letters follow small letters. In something random, small letters, capitals and digits take turns.
    private static bool IsMixed(ReadOnlySpan<char> window)
    {
        var digits = 0;
        var turns = 0;

        for (var i = 0; i < window.Length; i++)
        {
            if (char.IsAsciiDigit(window[i])) digits++;
            if (i > 0 && ClassOf(window[i]) != ClassOf(window[i - 1])) turns++;
        }

        return digits >= 3 ? turns >= 6 : turns >= 9;
    }

    private static int ClassOf(char c) => char.IsAsciiDigit(c) ? 0 : char.IsAsciiLetterLower(c) ? 1 : 2;

    private static bool IsQuote(char c) => c is '"' or '\'' or '`';

    // The text comes from a stranger's package. A pattern that takes too long throws, and the file is not shown.
    private static Regex Pattern(string pattern, RegexOptions options = RegexOptions.None) => new(pattern, options | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
