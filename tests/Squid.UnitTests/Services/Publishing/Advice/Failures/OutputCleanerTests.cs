using System.Linq;
using System.Text;
using System.Threading;
using Squid.Core.Services.Publishing.Advice.Failures;

namespace Squid.UnitTests.Services.Publishing.Advice.Failures;

/// <summary>What is left of what an app wrote before anybody is shown it: every row of the table of passwords an app may print.</summary>
public class OutputCleanerTests
{
    private const string Password = "p/w+ä\"1x";
    private const string Key = "-----BEGIN KEY-----\nabcdef123456\nzz9988776655\n-----END KEY-----";

    private static string Clean(string output, params KnownValue[] values) => string.Join('\n', OutputCleaner.Clean([output], new FailureSecrets(values), TimeSpan.FromSeconds(10), CancellationToken.None));

    private static KnownValue Secret(string value) => new("VALUE", value, true);

    private static KnownValue Plain(string value, string name = "VALUE") => new(name, value, false);

    [Theory]
    [InlineData("as it is: p/w+ä\"1x.")]
    [InlineData("in Base64: cC93K8OkIjF4 .")]
    [InlineData("in an address: p%2Fw%2B%C3%A4%221x.")]
    [InlineData("in an address, small: p%2fw%2b%c3%a4%221x.")]
    [InlineData("in JSON: p/w\\u002B\\u00E4\\u00221x.")]
    [InlineData("in other JSON: p/w+ä\\\"1x.")]
    public void AValueOfAVariable_IsTakenOut_HoweverItIsWritten(string output)
    {
        foreach (var known in new[] { Secret(Password), Plain(Password) })
        {
            var clean = Clean(output, known);

            clean.ShouldStartWith(output[..output.IndexOf(':')]);
            clean.ShouldContain("[hidden]");
            clean.ShouldNotContain("1x");
        }
    }

    [Theory]
    [InlineData("abcdef123456")]
    [InlineData("zz9988776655")]
    public void ALineOfALongValue_IsTakenOut(string line) => Clean($"bad line {line}", Secret(Key)).ShouldBe("bad line [hidden]");

    [Theory]
    [InlineData("postgres://user:pw-of-db@host/db", "pw-of-db")]
    [InlineData("postgres://user:p%40ss-w@host/db", "p@ss-w")]
    [InlineData("postgres://user:abc@host/db", "abc")]
    [InlineData("redis://:only-this@host:6379", "only-this")]
    [InlineData("Host=db;Username=app;Password=pw-of-db;Port=5432", "pw-of-db")]
    [InlineData("Host=db;Pwd='pw of db'", "pw of db")]
    [InlineData("DefaultEndpointsProtocol=https;AccountKey=abcd1234==", "abcd1234==")]
    [InlineData("https://host/hook?sig=xYz-12345", "xYz-12345")]
    public void APasswordInsideAValue_IsTakenOut_AlsoWhenTheWholeIsNoSecret(string value, string password)
    {
        Clean($"refused ({password}) again", Plain(value)).ShouldBe("refused ([hidden]) again");
        Clean($"refused ({password}) again", Secret(value)).ShouldBe("refused ([hidden]) again");
    }

    [Fact]
    public void AShortSecret_IsTakenOutAsAWord_AndNowhereElse() => Clean("x7 ax7 x7b (x7) x7", Secret("x7")).ShouldBe("[hidden] ax7 x7b ([hidden]) [hidden]");

    [Theory]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("3000")]
    public void AHarmlessValue_Stays_UnlessItIsASecretOrItsNameSaysSo(string value)
    {
        Clean($"it is {value} now", Plain(value)).ShouldBe($"it is {value} now");
        Clean($"it is {value} now", Secret(value)).ShouldBe("it is [hidden] now");
    }

    [Fact]
    public void ANumberNamedAsASecret_IsTakenOut() => Clean("it is 4711 now", Plain("4711", "ADMIN_PIN")).ShouldBe("it is [hidden] now");

    [Theory]
    [InlineData("password: hunter-of-foxes")]
    [InlineData("using ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    public void WhatSquidDoesNotKnow_IsTakenOutWhenItsNameOrItsShapeSaysSo(string output) => Clean(output).ShouldContain("[hidden]");

    // The one case no rule can find, and why the person reads the text first.
    [Fact]
    public void WhatNothingSaysIsASecret_Stays() => Clean("logged in with hunter").ShouldBe("logged in with hunter");

    [Theory]
    [InlineData("pass\u200Bword-one", "a character nobody sees")]
    [InlineData("pass\u001b[31mword-one\u001b[0m", "a colour")]
    [InlineData("pass\0word-one", "a control character")]
    [InlineData("pass\U000E0041word-one", "a tag")]
    [InlineData("pass\uFE00word-one", "the first variation selector")]
    [InlineData("pass\uFE0Fword-one", "the last variation selector")]
    [InlineData("pass\U000E0100word-one", "the first supplementary variation selector")]
    [InlineData("pass\U000E01EFword-one", "the last supplementary variation selector")]
    [InlineData("pass\u180Bword-one", "a Mongolian variation selector")]
    [InlineData("pass\u034Fword-one", "a combining grapheme joiner")]
    [InlineData("pass\u115Fword-one", "a Hangul initial filler")]
    [InlineData("pass\u1160word-one", "a Hangul vowel filler")]
    [InlineData("pass\u3164word-one", "a Hangul filler")]
    [InlineData("pass\uFFA0word-one", "a half-width Hangul filler")]
    [InlineData("pass\u17B4word-one", "a Khmer vowel that is never drawn")]
    [InlineData("pass\u2065word-one", "one that is kept for later")]
    [InlineData("pass\uFFF0word-one", "one that is kept for later")]
    public void AValueWithSomethingHiddenInIt_IsStillThatValue(string output, string because) => Clean(output, Secret("password-one")).ShouldBe("[hidden]", because);

    [Fact]
    public void AValueThatItselfHasSomethingHiddenInIt_IsFoundToo() => Clean("got pass\u200Bword-one", Secret("pass\u200Bword-one")).ShouldBe("got [hidden]");

    [Fact]
    public void WhatBeginsANewLineForSome_BeginsOneForAll() => Clean("a\rb\u2028c\fd\u0085e").ShouldBe("a\nb\nc\nd\ne");

    [Fact]
    public void WhatTheLogHidAlready_IsHiddenAlike() => Clean("token is ********").ShouldContain("[hidden]");

    [Fact]
    public void TheEndIsKept_InWholeLines_WithoutTheEmptyOnes()
    {
        OutputCleaner.LastOf(["one", "", "two", "three"], 2, 100).ShouldBe(["two", "three"]);
        OutputCleaner.LastOf(["one", "two", "three"], 100, 10).ShouldBe(["two", "three"]);
        OutputCleaner.LastOf(["one", "two", "three"], 100, 9).ShouldBe(["three"]);
    }

    [Fact]
    public void AVeryLongLine_IsCutBetweenCharacters()
    {
        var line = OutputCleaner.LastOf([new string('a', OutputCleaner.MaxLineLength - 1) + "😀😀"], 1, 10_000).Single();

        line.ShouldBe(new string('a', OutputCleaner.MaxLineLength - 1) + "…");
        Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(line)).ShouldBe(line);
    }
}
