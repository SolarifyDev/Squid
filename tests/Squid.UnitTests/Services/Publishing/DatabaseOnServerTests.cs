using System.Linq;
using System.Text;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>What Squid makes of the answer of a server about a database. The scripts themselves run against the real Docker in their own tests.</summary>
public class DatabaseOnServerTests
{
    private readonly Mock<ITargetScriptRunner> _scripts = new();
    private readonly AppDatabaseSetting _setting = new();
    private readonly Machine _machine = new() { Id = 1, Name = "web-01" };
    private readonly ServerVolume _volume = new() { Volume = "squid-shop-p7-e3-database-data", ProjectId = 7, EnvironmentId = 3 };

    private static string Line(params (string Key, string Value)[] values) => $"##squid[databaseAnswer {string.Join(' ', values.Select(v => $"{v.Key}=\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(v.Value))}\""))}]";

    private void Says(bool success, params string[] lines) => _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).ReturnsAsync(new ScriptExecutionResult { Success = success, ExitCode = success ? 0 : 1, LogLines = [.. lines] });

    private Task<DatabaseWorkResult> BackUpAsync(CancellationToken ct = default) => new DatabaseOnServer(_scripts.Object, new ServiceMessageParser(), _setting).BackUpAsync(_machine, _volume, "20261229-031500-9.dump", ct);

    [Fact]
    public async Task AGoodBackup_IsToldWithItsSize_AndWhatIsThereThen()
    {
        Says(true, "something", Line(("state", "done"), ("size", "5000000000"), ("smaller", "1"), ("backups", "a.dump\nb.dump")));

        var answer = await BackUpAsync();

        (answer.Code, answer.Size, answer.IsMuchSmaller, answer.IsSavedBefore).ShouldBe((null, 5_000_000_000, true, false));
        answer.Backups.ShouldBe(["a.dump", "b.dump"]);
    }

    // state, code, whether the script ended well → what is made of it
    [Theory]
    [InlineData("failed", AppDatabaseProblems.BackupFailed, true, AppDatabaseProblems.BackupFailed)]
    [InlineData("failed", "made_up", true, AppDatabaseProblems.ServerDidNotAnswer)]
    [InlineData("done", "", false, AppDatabaseProblems.ServerDidNotAnswer)]
    [InlineData(null, null, true, AppDatabaseProblems.ServerDidNotAnswer)]
    public async Task OnlyWhatTheScriptSays_AndOnlyWhenItEndedWell_Counts(string state, string code, bool success, string expected)
    {
        Says(success, state == null ? "nothing" : Line(("state", state), ("code", code), ("size", "1")));

        var answer = await BackUpAsync();

        answer.Code.ShouldBe(expected);
        answer.Backups.ShouldBeNull("nothing is known of the backups there");
    }

    [Fact]
    public async Task TooLittleRoom_IsToldInNumbers()
    {
        Says(true, Line(("state", "failed"), ("code", "no_room"), ("free", "1200"), ("needed", "3000")));

        (await BackUpAsync()).ShouldSatisfyAllConditions(a => a.Code.ShouldBe(AppDatabaseProblems.NoRoom), a => a.Detail.ShouldBe("1200 MB are free, 3000 MB are needed"));
    }

    [Fact]
    public async Task WhoUsesTheDatabase_IsToldByName()
    {
        Says(true, Line(("state", "failed"), ("code", "database_in_use"), ("usedBy", "squid-shop-web\nsquid-shop-worker\n")));

        var answer = await new DatabaseOnServer(_scripts.Object, new ServiceMessageParser(), _setting).DeleteAsync(_machine, _volume, CancellationToken.None);

        AppDatabaseWords.Of(AppDatabaseWorkKinds.Delete, answer.Code, answer.Detail).ShouldContain("(squid-shop-web, squid-shop-worker)");
    }

    [Fact]
    public async Task AServerThatDoesNotAnswer_IsAnAnswer_AndSquidStoppingIsNot()
    {
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).Returns<Machine, string, ScriptSyntax, CancellationToken>(async (_, _, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });
        _setting.Patience = TimeSpan.FromMilliseconds(50);
        (await BackUpAsync()).Code.ShouldBe(AppDatabaseProblems.TookTooLong);

        _setting.Patience = TimeSpan.FromMinutes(1);
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Should.ThrowAsync<OperationCanceledException>(() => BackUpAsync(stopping.Token));

        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("connection refused"));
        (await BackUpAsync()).ShouldSatisfyAllConditions(a => a.Code.ShouldBe(AppDatabaseProblems.ServerDidNotAnswer), a => a.Detail.ShouldBe("connection refused"));
    }

    [Fact]
    public void EveryCodeOfTheScripts_IsKnown_AndHasWords()
    {
        var scripts = DatabaseOnServer.BackupScript(_volume, "20261229-031500-9.dump", _setting) + DatabaseOnServer.RestoreScript(_volume, "20261228-031500-9.dump", "20261229-031500-9.dump", _setting) + DatabaseOnServer.DeleteScript(_volume);
        var used = System.Text.RegularExpressions.Regex.Matches(scripts, @"\b(?:refuse|give_back) ([a-z_]+)").Select(m => m.Groups[1].Value).Distinct().ToList();

        used.Count.ShouldBeGreaterThan(6);
        used.ShouldBeSubsetOf(AppDatabaseProblems.All);

        foreach (var kind in new[] { AppDatabaseWorkKinds.Backup, AppDatabaseWorkKinds.Restore, AppDatabaseWorkKinds.Delete })
            AppDatabaseProblems.All.Where(c => c != AppDatabaseProblems.Interrupted).Select(c => AppDatabaseWords.Of(kind, c, null)).ShouldAllBe(words => !words.StartsWith("Squid was stopped"));
    }
}
