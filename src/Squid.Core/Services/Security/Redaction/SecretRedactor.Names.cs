using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Variables;

namespace Squid.Core.Services.Security.Redaction;

/// <summary>Finds the names that say their value is a secret, in whatever way a file ties a value to a name.</summary>
public sealed partial class SecretRedactor
{
    private const string Name = @"(?<![\w$.\-])(?<name>(?>[\w$.\-]+))";

    // "password": x, password = x, password => x, password := x, password: string = x, Password { get; } = x, config["password"] = x, \"password\": x
    private static readonly Regex Assigned = Pattern(Name + @"(?>[\\""'`\])?!]{0,4}(?:\[[^\[\]\r\n]{0,60}\]){0,3})(?:[ \t]*[(（][^()（）\r\n]{0,40}[)）])?(?:\s*\{\s*get\b[^}\r\n]{0,60}\})?(?:[ \t]+[\w.*<>\[\]?]{1,60}(?=[ \t]*:?=))?\s{0,20}(?<sign>=>|[:?+|&.]{0,2}={1,3}|!={1,2}|::?|：|\|)");

    // env("PASSWORD", "x"), ["--password", "x"], withPassword("x"), PASSWORD 'x'
    private static readonly Regex BeforeText = Pattern(Name + @"(?:\\?[""'`]\s*,|\s*\(|[ \t]+)\s*(?=[A-Za-z@$]{0,2}\\?[""'`])");

    // --token x, ENV TOKEN x, password x
    private static readonly Regex BeforeSpace = Pattern(@"(?<![\w$.\-])(?:--(?<name>[\w\-]+)|(?i:ENV|ARG|SetEnv|export)[ \t]+(?<name>[\w.\-]+)|(?i:(?<name>[\w.\-]*(?:password|passwd|requirepass|masterauth|passphrase|auth_?token|access[_-]?token|api[_-]?key|secret[_-]?key|client[_-]?secret))))[ \t]+(?=[^\s=:|])");

    private static readonly Regex Element = Pattern(@"<(?<name>[\w:.\-]+)(?:\s[^<>]*)?(?<!/)>");

    private static readonly Regex MoreNames = Pattern(@"(?:^|_)(?:AUTHORIZATION|COOKIES?|SIG|PASSPHRASE)\z");

    private static readonly Regex NamesInOtherLanguages = Pattern("密码|密碼|口令|密钥|密鑰|令牌|パスワード|비밀번호|passwort|kennwort|contraseña|mot_?de_?passe|senha|пароль", RegexOptions.IgnoreCase);

    // [secrets] in a file of sections: every value up to the next one.
    private static readonly Regex Section = Pattern(@"^[ \t]*\[{1,2}(?<name>[^\[\]\r\n]{1,128})\]{1,2}[ \t]*(?:[#;][^\r\n]*)?\r?$(?<content>(?:\n(?![ \t]*\[)[^\n]*)*)", RegexOptions.Multiline);

    private static readonly Regex KubernetesSecret = Pattern(@"[""']?kind[""']?[ \t]*:[ \t]*[""']?\w*Secret[""']?[ \t]*(?:[,}#]|\r?$)", RegexOptions.Multiline);
    private static readonly Regex TableRule = Pattern(@"^[ \t]*\|?[ \t]*:?-{2,}[ \t:|\-]*\|[ \t:|\-]*\r?\z");
    private static readonly Regex KubernetesData = Pattern(@"(?<![\w])(?:data|stringData|encryptedData)[""']?\s*:");

    // The name of one thing written as the value of another: name: DB_PASSWORD, <add key="DbPassword" ...>, <param-name>password</param-name>.
    private static readonly Regex NamedByField = Pattern(@"(?<![\w])(?<field>(?:[\w]+-)?(?:name|key|id|variable|var|env|field|property))(?:\\?[""']?\s*[:=>]\s*|[ \t]+(?=[""']))\\?[""']?(?<name>[\w$.:\-]+)", RegexOptions.IgnoreCase);

    private static readonly Regex ValueField = Pattern(@"(?<![\w])(?:[\w]+-)?(?:value|val|default|defaultValue|content|data|text|plaintext|stringValue)\\?[""']?\s*(?<sign>[:=>])", RegexOptions.IgnoreCase);

    private static readonly Regex BeforeItsValue = Pattern(@"\G\s*(?<quote>[""']?)[\w$.:\-]{1,128}\k<quote>[ \t]*,?\s*[""']?value[""']?\s*[:=]", RegexOptions.IgnoreCase);
    private static readonly Regex BehindItsValue = Pattern(@"(?:[<{][^<>{}]*[\s""'{,]value[""']?\s*[:=][^<>{}]*|<entry\b[^<>]*)\z", RegexOptions.IgnoreCase);

    private const int MaxPairDistance = 2000;

    private void HideNamedValues()
    {
        foreach (var pattern in new[] { Assigned, BeforeText, BeforeSpace }) HideAfter(pattern);

        HideElements();
        HideSections();
        HideKubernetesSecrets();
        HideTableColumns();
    }

    private void HideSections()
    {
        foreach (Match section in Section.Matches(_text))
            if (IsSecret(section.Groups["name"].Value, "?")) HideNested(section.Groups["content"].Index, section.Groups["content"].Index + section.Groups["content"].Length);
    }

    private void HideKubernetesSecrets()
    {
        if (!KubernetesSecret.IsMatch(_text)) return;

        foreach (var (start, end) in Documents())
            if (KubernetesSecret.IsMatch(_text[start..end]))
                foreach (Match data in KubernetesData.Matches(_text[start..end])) HideValue(start + data.Index + data.Length, ":");
    }

    private IEnumerable<(int Start, int End)> Documents()
    {
        var start = 0;

        for (var next = _text.IndexOf("\n---", StringComparison.Ordinal); next >= 0; next = _text.IndexOf("\n---", start, StringComparison.Ordinal))
        {
            yield return (start, next);
            start = next + 1;
        }

        yield return (start, _text.Length);
    }

    // | user | password | with the values in the rows below.
    private void HideTableColumns()
    {
        var secret = new HashSet<int>();
        var previous = (Start: 0, End: 0);

        for (var start = 0; start < _text.Length; start = EndOfLine(start) + 1)
        {
            var end = EndOfLine(start);

            if (TableRule.IsMatch(_text[start..end])) secret = Cells(previous.Start, previous.End).Where(c => IsSecret(_text[c.Start..c.End], "?")).Select(c => c.Column).ToHashSet();
            else if (!_text.AsSpan(start, end - start).Contains('|')) secret.Clear();
            else foreach (var cell in Cells(start, end).Where(c => secret.Contains(c.Column))) Hide(cell.Start, cell.End);

            previous = (start, end);
        }
    }

    private IEnumerable<(int Column, int Start, int End)> Cells(int start, int end)
    {
        if (_text[SkipBlanks(start)] == '|') start = SkipBlanks(start) + 1;

        for (var column = 0; start < end; column++)
        {
            var next = _text.IndexOf('|', start, end - start);

            yield return (column, start, next < 0 ? end : next);

            start = next < 0 ? end : next + 1;
        }
    }

    // After a name that is no secret the search goes on right behind the name, as in "note: password: x". What was hidden is not looked at again.
    private void HideAfter(Regex pattern)
    {
        var match = pattern.Match(_text);

        while (match.Success)
        {
            var name = match.Groups["name"];
            var end = match.Index + match.Length;
            var done = IsKeyOfPair(name, end) ? 0 : HideValueOf(name.Value, end, match.Groups["sign"].Value);

            match = pattern.Match(_text, Math.Max(done, name.Index + name.Length));
        }
    }

    // In <add key="PORT" value="3000" /> the key is a name. HidePairs looks at what belongs to it.
    private bool IsKeyOfPair(Group name, int at)
    {
        if (!name.Value.Equals("key", StringComparison.OrdinalIgnoreCase)) return false;

        return BeforeItsValue.IsMatch(_text, at) || BehindItsValue.IsMatch(_text[Math.Max(0, name.Index - MaxPairDistance)..name.Index]);
    }

    private int HideValueOf(string name, int at, string sign = "") => IsSecret(name, PlainValueAt(at)) ? HideValue(at, sign) : 0;

    private static bool IsSecret(string name, string value) => VariableClassifier.NamesSecret(name, value) || MoreNames.IsMatch(string.Join('_', VariableName.WordsOf(name))) || NamesInOtherLanguages.IsMatch(name);

    // The value as one word, for the few that show a name is only about a secret: true, or 3600. Null when it is anything longer.
    private string PlainValueAt(int at)
    {
        var match = PlainValue.Match(_text, at);

        return match.Success ? match.Groups["value"].Value : "?";
    }

    private void HideElements()
    {
        var neverClosed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = 0;

        foreach (Match element in Element.Matches(_text))
            if (element.Index >= done) done = HideElement(element, neverClosed);
    }

    private int HideElement(Match element, HashSet<string> neverClosed)
    {
        var name = element.Groups["name"].Value;
        var named = NamedByField.Matches(element.Value).Any(field => IsSecret(field.Groups["name"].Value, "?"));

        if (!named && !IsSecret(name, "?")) return 0;

        var start = element.Index + element.Length;
        var close = neverClosed.Contains(name) ? -1 : _text.IndexOf($"</{name}", start, StringComparison.OrdinalIgnoreCase);
        var end = close >= 0 ? close : EndOfLine(start);

        if (close < 0) neverClosed.Add(name);
        if (!named && !IsSecret(name, _text[start..end].Trim())) return 0;

        Hide(start, end);

        return end;
    }

    private void HidePairs()
    {
        var names = NamedByField.Matches(_text).ToList();
        var values = ValueField.Matches(_text).ToList();

        for (var i = 0; i < names.Count; i++)
        {
            if (!IsSecret(names[i].Groups["name"].Value, "?")) continue;

            var next = names.Skip(i + 1).TakeWhile(n => n.Index - names[i].Index < MaxPairDistance).FirstOrDefault(n => IsSameField(n, names[i]));
            var previous = names.Take(i).Reverse().TakeWhile(n => names[i].Index - n.Index < MaxPairDistance).FirstOrDefault(n => IsSameField(n, names[i]));

            HideFollowingValues(names[i], values, next?.Index ?? _text.Length);
            HideValuesBefore(names[i], values, previous == null ? 0 : previous.Index + previous.Length);
        }
    }

    // The same field once more begins the next entry. Any other one (an id, a description that says "key = ...") is still in this entry.
    private bool IsSameField(Match other, Match name)
    {
        if (!other.Groups["field"].Value.Equals(name.Groups["field"].Value, StringComparison.OrdinalIgnoreCase)) return false;

        var lineStart = other.Index == 0 ? 0 : _text.LastIndexOf('\n', other.Index - 1) + 1;
        var before = _text[lineStart..other.Index].TrimEnd(' ', '\t', '"', '\'', '-', '\\');

        return before.Length == 0 || before[^1] is '{' or ',' or '<' || before.LastIndexOf('<') > before.LastIndexOf('>');
    }

    private void HideFollowingValues(Match name, List<Match> values, int end)
    {
        var start = name.Index + name.Length;

        HideFieldValues(values, start, Math.Min(end, start + MaxPairDistance), name.Groups["name"].Value);
    }

    // A value may stand before its name, in the same entry: not on the other side of a bracket, a tag, or the dash that begins the next one.
    private void HideValuesBefore(Match name, List<Match> values, int previousName)
    {
        var start = Math.Max(previousName, name.Index - MaxPairDistance);
        var lineStart = _text.LastIndexOf('\n', Math.Max(name.Index - 1, 0)) + 1;

        if (_text[lineStart..name.Index].TrimStart().StartsWith('-')) start = Math.Max(start, lineStart);

        start += _text.AsSpan(start, name.Index - start).LastIndexOfAny('{', '}', '<') + 1;

        HideFieldValues(values, start, name.Index, name.Groups["name"].Value);
    }

    private void HideFieldValues(List<Match> values, int start, int end, string name)
    {
        foreach (var field in values.SkipWhile(f => f.Index < start).TakeWhile(f => f.Index < end)) HideFieldValue(field, name);
    }

    private void HideFieldValue(Match field, string name)
    {
        var at = field.Index + field.Length;

        if (field.Groups["sign"].Value != ">") HideValueOf(name, at, field.Groups["sign"].Value);
        else if (_text.IndexOf("</", at, StringComparison.Ordinal) is var close) Hide(at, close >= 0 ? close : EndOfLine(at));
    }
}
