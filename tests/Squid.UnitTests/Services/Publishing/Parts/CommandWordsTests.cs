using Squid.Core.Services.Publishing.Parts;

namespace Squid.UnitTests.Services.Publishing.Parts;

public class CommandWordsTests
{
    [Theory]
    [InlineData("node worker.js", "node|worker.js")]
    [InlineData("  node\t worker.js  ", "node|worker.js")]
    [InlineData("say \"two  words\" 'and more'", "say|two  words|and more")]
    [InlineData("a\"b c\"d'e f'", "ab cde f")]
    [InlineData("say \"\" ''", "say||")]
    [InlineData("say \\\" \\  \"a\\\"b\\n\" 'c\\d'", "say|\"| |a\"b\\n|c\\d")]
    [InlineData("say it\"'\"s", "say|it's")]
    [InlineData("-x `id` (a) *.js", "-x|`id`|(a)|*.js")]
    [InlineData("ends with \\", "ends|with|\\")]
    [InlineData("node app.js --mode=x", "node|app.js|--mode=x")]
    [InlineData("\"A=b\" c", "A=b|c")]
    public void ACommand_IsSplitAsAShellDoes(string command, string words) => CommandWords.Of(command).ShouldBe(words.Split('|'));

    [Theory]
    [InlineData("a && b")]
    [InlineData("a & b")]
    [InlineData("a | b")]
    [InlineData("a; b")]
    [InlineData("a > /log")]
    [InlineData("a < /in")]
    [InlineData("a --port $PORT")]
    [InlineData("NODE_ENV=production node worker.js")]
    [InlineData("  _a1='b c' d")]
    public void WhatNeedsAShell_IsGivenToOne_AsItIsWritten(string command) => CommandWords.Of(command).ShouldBe(["sh", "-c", command]);

    [Theory]
    [InlineData("say \"open")]
    [InlineData("say 'open")]
    [InlineData("say \"a\\\"")]
    [InlineData("a && 'b")]
    public void AnOpenQuote_IsNoCommand(string command) => CommandWords.Of(command).ShouldBeNull();
}
