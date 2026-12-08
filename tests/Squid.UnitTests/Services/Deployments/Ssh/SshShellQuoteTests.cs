using System.IO;
using System.Linq;
using System.Collections.Generic;
using Squid.Core.Services.DeploymentExecution.Ssh;

namespace Squid.UnitTests.Services.Deployments.Ssh;

public class SshShellQuoteTests
{
    public static IEnumerable<object[]> HostileValues() => new[]
    {
        "/plain/path", "with space", "it's", "'''", "\"dq\"", "$HOME", "${HOME}", "$(touch /tmp/squid-pwned)", "`touch /tmp/squid-pwned`", "a;touch /tmp/squid-pwned", "a&&b||c", "a|b",
        "a\\b", "a\nb", "-rf", "~", "*", "a b'c\"d$e`f;g", "", "unicode-é-中"
    }.Select(v => new object[] { v });

    [Theory]
    [MemberData(nameof(HostileValues))]
    public void Quote_MakesTheValueOneLiteralWord_ForARealShell(string value)
    {
        var output = RunSh($"printf %s {SshShell.Quote(value)}");

        output.ShouldBe(value);
    }

    [Fact]
    public void Quote_NeverLetsAHostileValueRunACommand()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"squid-pwned-{Guid.NewGuid():N}");

        RunSh($"printf %s {SshShell.Quote($"`touch {marker}` $(touch {marker}) ;touch {marker}")}");

        File.Exists(marker).ShouldBeFalse();
    }

    [Fact]
    public void Quote_RefusesANullCharacter_WhichNoShellWordCanCarry()
    {
        Should.Throw<ArgumentException>(() => SshShell.Quote("a\0b"));
    }

    [Theory]
    [InlineData("/a/b", "'/a/b'")]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData(null, "''")]
    public void Quote_PinsTheExactForm(string value, string expected)
    {
        SshShell.Quote(value).ShouldBe(expected);
    }

    // ── every command the transport builds from a path goes through it ────

    private const string Hostile = "/base dir/it's `x` $(y) \"z\" ;w";
    private const string QuotedHostile = "'/base dir/it'\\''s `x` $(y) \"z\" ;w'";

    [Fact]
    public void ExtractCommand_QuotesBothPaths_ForTarAndZip()
    {
        SshPackageTransfer.BuildExtractCommand("/a/p's.tar.gz", Hostile).ShouldBe($"cd -- {QuotedHostile} && tar -xzf '/a/p'\\''s.tar.gz'");
        SshPackageTransfer.BuildExtractCommand("/a/p.tar", Hostile).ShouldContain("tar -xf '/a/p.tar'");
        SshPackageTransfer.BuildExtractCommand("/a/p.nupkg", Hostile).ShouldBe($"cd -- {QuotedHostile} && unzip -q -o '/a/p.nupkg'");
    }

    [Fact]
    public void RemoveWorkDirectory_QuotesThePath()
    {
        SshExecutionStrategy.BuildRemoveWorkDirectoryCommand(Hostile).ShouldBe($"rm -rf -- {QuotedHostile}");
    }

    [Fact]
    public void Sha256Command_QuotesThePath()
    {
        SshFileTransfer.BuildSha256Command(Hostile).ShouldBe($"sha256sum -- {QuotedHostile} | awk '{{ print $1 }}'");
    }

    [Fact]
    public void KillCommand_QuotesThePattern_ForBothSignals()
    {
        var command = SshExecutionStrategy.BuildKillCommand("/w/Work/12");

        command.ShouldBe("pkill -TERM -f '/w/Work/12([^0-9]|$)' 2>/dev/null; sleep 5; pkill -KILL -f '/w/Work/12([^0-9]|$)' 2>/dev/null; true");
        SshExecutionStrategy.BuildKillCommand("/w/it's").ShouldContain("'/w/it'\\''s([^0-9]|$)'");
    }

    [Fact]
    public void ExecutionCommandLine_QuotesTheWorkDirectory()
    {
        SshExecutionStrategy.BuildExecutionCommandLine(Hostile, "bash './script.sh'").ShouldBe($"cd -- {QuotedHostile} && bash './script.sh'");
    }

    [Fact]
    public void OldWorkDirectoryCleanup_QuotesTheParent_AndNeverReReadsANameThroughXargs()
    {
        var command = SshExecutionStrategy.BuildOldWorkDirectoriesCleanupCommand(Hostile);

        command.ShouldStartWith($"cd -- {QuotedHostile} 2>/dev/null && ls -1dt */");
        command.ShouldNotContain("xargs");
        command.ShouldContain("while IFS= read -r old; do rm -rf -- \"$old\"; done");
    }

    [Fact]
    public void OldWorkDirectoryCleanup_RemovesOnlyTheOldOnes_AndATrickyNameIsJustAName()
    {
        var parent = Path.Combine(Path.GetTempPath(), $"squid-cleanup-{Guid.NewGuid():N}", "it's a dir");
        Directory.CreateDirectory(parent);

        try
        {
            var names = Enumerable.Range(0, 13).Select(i => i == 3 ? "name with 'quote' and $x" : $"task{i}").ToList();

            for (var i = 0; i < names.Count; i++)
            {
                var dir = Directory.CreateDirectory(Path.Combine(parent, names[i]));
                dir.LastWriteTimeUtc = DateTime.UtcNow.AddMinutes(-(names.Count - i));
            }

            RunSh(SshExecutionStrategy.BuildOldWorkDirectoriesCleanupCommand(parent));

            Directory.GetDirectories(parent).Select(Path.GetFileName).OrderBy(n => n).ShouldBe(names.Skip(names.Count - SshExecutionStrategy.RetentionKeepCount).OrderBy(n => n));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(parent)!, true);
        }
    }

    private static string RunSh(string command)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", new[] { "-c", command }) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
        var output = process!.StandardOutput.ReadToEnd();
        process.WaitForExit();

        return output;
    }
}
