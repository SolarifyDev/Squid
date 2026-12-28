using System.Text.RegularExpressions;

namespace Squid.Core.Services.Security.Redaction;

/// <summary>Finds secrets by where they stand: in a call, in a list of arguments, in the lines handed to a command, in a row of a table, or behind the option of a command.</summary>
public sealed partial class SecretRedactor
{
    private const int MaxInsertRows = 10_000;

    // setPassword(user, "x"), basicAuth("admin", "x"). With a blank before the bracket it may be prose, "the password (it's in the vault)", so there a text has to come first or behind a comma.
    private static readonly Regex Call = Pattern(Name + @"(?:\(|[ \t]+\((?=(?:[^()\r\n""'`]*,)?\s*[bfru@$]{0,2}\\?[""'`]))");

    // An option that is one item of a list, with its value in the next: "- --password" and "- x" below it, or [--password, x].
    private static readonly Regex OptionItem = Pattern(@"(?:^[ \t]*-[ \t]+[""']?--?(?<name>[\w.\-]+)[""']?[ \t]*\r?\n[ \t]*-[ \t]+|(?<=[\[,]\s{0,20})[""']?--?(?<name>[\w.\-]+)[""']?\s*,)", RegexOptions.Multiline);

    // Lines handed to a command, or a text of several lines, up to the word named here.
    private static readonly Regex Heredoc = Pattern(@"<<<?[-~]?(?<blank>[ \t]*)(?<quote>[""'`]?)(?<end>[A-Za-z_]\w*)\k<quote>");
    private static readonly Regex Words = Pattern(@"[\w\-]+");

    private static readonly Regex Insert = Pattern(@"\bINSERT\s+(?:\w+\s+){0,3}INTO\s+(?<table>[^\s()]{1,200})\s*(?<columns>\()", RegexOptions.IgnoreCase);
    private static readonly Regex Values = Pattern(@"\G\s*(?:OVERRIDING\s+\w+\s+VALUE\s+)?VALUES?\s*(?=\()", RegexOptions.IgnoreCase);
    private static readonly Regex NextRow = Pattern(@"\G\s*,\s*(?=\()");

    // What a command takes as its secret. A command may go on behind a backslash, or as a list with one argument in a line.
    private const string Gap = @"(?:\\\r?\n|\r?\n[ \t]*-(?=[ \t])|[^\r\n]){0,300}?";
    private const string Argument = @"[ \t=""',]*(?:\r?\n[ \t]*-[ \t]+[""']?)?(?<value>[^\s""',]+)";

    private static readonly Regex[] CommandSecrets =
    [
        Pattern(@"\b(?:sshpass|mysql\w*|mariadb[\w-]*|mongo\w*|login|useradd|usermod|redis-cli|7z\w{0,2})\b" + Gap + @"[\s""']-[pa]" + Argument),
        Pattern(@"\b(?:sqlcmd|bcp|zip|unzip)\b" + Gap + @"[\s""']-P" + Argument),
        Pattern(@"\bopenssl\b" + Gap + @"[\s""']-k" + Argument),
        Pattern(@"\bldap\w+\b" + Gap + @"[\s""']-w" + Argument),
        Pattern(@"\brabbitmqctl\b" + Gap + @"\b(?:add_user|change_password|authenticate_user)[ \t]+(?:--[ \t]+)?\S+[ \t]+(?<value>[^\r\n]+)"),
        Pattern(@"\bnet1?(?:\.exe)?[ \t]+user[ \t]+(?:""[^""\r\n]*""|\S+)[ \t]+(?<value>[^\s/][^\r\n]*)", RegexOptions.IgnoreCase),
        Pattern(@"--from-literal[ \t=]+[""']?[\w.\-]+=(?<value>""[^""]*""|'[^']*'|[^\s""']+)"),
        Pattern(@"(?<![\w-])(?:-u|--user)[ =]*[""']?[^\s:""']*:(?<value>[^\s""']+)"),
        Pattern(@"\bIDENTIFIED[ \t]+(?:WITH[ \t]+\S+[ \t]+)?(?:BY|AS)[ \t]+(?:PASSWORD[ \t]+)?(?<value>'[^']*'|""[^""]*""|[^\s;]+)", RegexOptions.IgnoreCase),
        Pattern(@"\bConvertTo-SecureString\b[ \t]*(?<value>[^\r\n|]+)", RegexOptions.IgnoreCase)
    ];

    // echo x | docker login --password-stdin
    private static readonly Regex PipedSecret = Pattern(@"(?<!\|)\|(?!\|)" + Gap + @"(?:--password-stdin\b|\bbase64\b|\bchpasswd\b|\bpasswd\b|\bConvertTo-SecureString\b|\bsecret[ \t]+create\b|\bsudo\b[^\r\n|]{0,40}[ \t]-S\b)", RegexOptions.IgnoreCase);
    private static readonly Regex Echo = Pattern(@"\b(?:echo|printf|Write-Output)\b(?:[ \t]+-\w+)*[ \t]+", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);
    private static readonly Regex OnlyAVariable = Pattern(@"^[""']?\$(?:\w+|\{\w+\}|env:\w+)[""']?\z");

    // 密碼是 x, contraseña es x. No blank has to stand between them in Chinese and Japanese, where the name, the verb and the value are then one word.
    private static readonly Regex SaidInOtherLanguages = Pattern(@"(?:(?:密码|密碼|口令|密钥|密鑰|令牌|パスワード|비밀번호)[^\S\r\n]*(?:是|为|為|係|即|は|는|은)|(?:passwort|kennwort|contraseña|mot de passe|senha|пароль)[ \t]+(?:ist|lautet|es|est|é|это|-|—))[ \t]*[:：]?[ \t]*", RegexOptions.IgnoreCase);

    private void HideCommands()
    {
        HideCalls();
        HideNextItems();
        HideHeredocs();
        HideInsertedRows();
        HideCommandSecrets();
        HidePiped();

        foreach (var said in Each(SaidInOtherLanguages)) HideLine(said.Index + said.Length, false);
    }

    // Which of the arguments is the secret nobody can tell, so every text in the brackets goes. Names and numbers stay.
    private void HideCalls()
    {
        var done = 0;

        foreach (var call in Each(Call))
        {
            if (call.Index < done || !IsSecret(call.Groups["name"].Value, "?")) continue;

            var open = call.Index + call.Length - 1;

            done = EndOfBracket(open);

            HideTexts(open + 1, done);
        }
    }

    private void HideTexts(int at, int end)
    {
        while (at < end)
        {
            Check();

            var next = IsQuote(_text[at]) ? EndOfText(at) : at + 1;

            if (IsQuote(_text[at])) Hide(at + 1, next - 1 > at && IsQuote(_text[next - 1]) ? next - 1 : next);

            at = next;
        }
    }

    private void HideNextItems()
    {
        foreach (var option in Each(OptionItem)) HideValueOf(option.Groups["name"].Value, option.Index + option.Length);
    }

    // A secret name anywhere on the line that opens it is enough: PASSWORD=$(cat <<EOF, or cat > password <<EOF.
    private void HideHeredocs()
    {
        var neverClosed = new HashSet<string>(StringComparer.Ordinal);
        var done = 0;

        foreach (var heredoc in Each(Heredoc))
        {
            if (heredoc.Index < done || !IsLineWithSecretName(heredoc.Index)) continue;

            var start = EndOfLine(heredoc.Index);
            var word = heredoc.Groups["end"].Value;
            var end = neverClosed.Contains(word) ? -1 : LineThatBeginsWith(word, start);

            if (end < 0) neverClosed.Add(word);

            // "a << b" is arithmetic, or the output of a program, when no line ends it.
            if (end < 0 && heredoc.Groups["blank"].Length > 0) continue;

            done = end < 0 ? _text.Length : end;

            Hide(start, done);
        }
    }

    private bool IsLineWithSecretName(int at)
    {
        var start = StartOfLine(at);

        return Each(Words, _text[start..EndOfLine(at)]).Any(word => IsSecret(word.Value, "?"));
    }

    private int LineThatBeginsWith(string word, int lineEnd)
    {
        for (var next = lineEnd + 1; next < _text.Length; next = EndOfLine(next) + 1)
        {
            Check();

            var first = SkipBlanks(next);
            var behind = first + word.Length;

            if (string.CompareOrdinal(_text, first, word, 0, word.Length) == 0 && (behind >= _text.Length || !char.IsLetterOrDigit(_text[behind]) && _text[behind] != '_')) return next;
        }

        return -1;
    }

    private void HideInsertedRows()
    {
        var done = 0;

        foreach (var insert in Each(Insert))
        {
            if (insert.Index < done) continue;

            var open = insert.Groups["columns"].Index;
            var end = EndOfBracket(open);
            var all = IsSecret(insert.Groups["table"].Value, "?");
            var secret = Items(open, end).Where(c => all || IsSecret(_text[c.Start..c.End].Trim(' ', '\t', '\r', '\n', '"', '`', '\'', '[', ']'), "?")).Select(c => c.Column).ToHashSet();

            done = secret.Count == 0 ? end : HideRows(end, secret);
        }
    }

    private int HideRows(int at, HashSet<int> secret)
    {
        var next = Values.Match(_text, at);

        for (var row = 0; next.Success && row < MaxInsertRows; row++)
        {
            Check();

            var open = next.Index + next.Length;

            at = EndOfBracket(open);

            foreach (var cell in Items(open, at).Where(c => secret.Contains(c.Column))) Hide(cell.Start, cell.End);

            next = NextRow.Match(_text, at);
        }

        return at;
    }

    // What stands between the commas of a bracket, without the brackets.
    private IEnumerable<(int Column, int Start, int End)> Items(int open, int end)
    {
        var column = 0;
        var start = open + 1;
        var last = end - 1 > open && _text[end - 1] == ')' ? end - 1 : end;

        for (var at = start; at < last; at++)
        {
            Check();

            if (IsQuote(_text[at])) at = EndOfText(at) - 1;
            else if (_text[at] == '(') at = EndOfBracket(at) - 1;
            else if (_text[at] == ',')
            {
                yield return (column++, start, at);
                start = at + 1;
            }
        }

        yield return (column, start, last);
    }

    private void HideCommandSecrets()
    {
        foreach (var pattern in CommandSecrets)
            foreach (var match in Each(pattern)) HideWithRest(match.Groups["value"].Index, match.Groups["value"].Index + match.Groups["value"].Length);
    }

    private void HidePiped()
    {
        var done = 0;

        foreach (var pipe in Each(PipedSecret))
        {
            var start = Math.Max(done, StartOfLine(pipe.Index));

            done = pipe.Index;

            if (Echo.Match(_text[start..done]) is not { Success: true } echo) HideTexts(start, done);
            else if (!OnlyAVariable.IsMatch(_text[(start + echo.Index + echo.Length)..done].Trim())) Hide(start + echo.Index + echo.Length, done);
        }
    }
}
