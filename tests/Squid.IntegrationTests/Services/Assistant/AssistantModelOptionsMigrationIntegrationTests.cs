using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on real Postgres: the script that moves the four fixed limits into the one options column. The database has been migrated to the latest script, so a test puts a row back in the shape the previous
/// version wrote (old columns holding what it stored, options empty), runs the script's own text, and reads what came out, twice.
/// </summary>
public class AssistantModelOptionsMigrationIntegrationTests : IntegrationTestBase<AssistantModelOptionsMigrationIntegrationTests>
{
    private const string ScriptName = "20261221_add_assistant_model_options.sql";

    public AssistantModelOptionsMigrationIntegrationTests() : base("AssistantModelOptionsMigration", "squid_it_assistant_options_migration")
    {
    }

    private static string ScriptText() => File.ReadAllText(Path.Combine(Path.GetDirectoryName(typeof(DbUpRunner).Assembly.Location)!, DbUpRunner.ScriptFolder, ScriptName));

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var connection = new NpgsqlConnection(connectionString);

        await connection.OpenAsync();

        return connection;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    }

    // The row as the previous version left it: its four limits in the old columns, and no options.
    private Task PreviousVersionRowAsync(int concurrent, int turns, int tokens, int seconds, string options = "{}") => ExecuteAsync($"DELETE FROM assistant_model_settings; INSERT INTO assistant_model_settings (id, enabled, format, endpoint, model, max_concurrent_conversations, max_turns_per_run, max_output_tokens_per_turn, max_run_duration_seconds, options) VALUES (1, false, 'openai-chat', 'https://a.example', 'm', {concurrent}, {turns}, {tokens}, {seconds}, '{options}'::jsonb)");

    private Task<string> OptionsAsync() => ScalarAsync("SELECT options::text FROM assistant_model_settings WHERE id = 1");

    private async Task<AssistantModelOptions> ParsedAsync() => AssistantModelOptionsJson.Parse(await OptionsAsync());

    private async Task RunScriptTwiceAsync()
    {
        await ExecuteAsync(ScriptText());
        await ExecuteAsync(ScriptText());
    }

    [Fact]
    public async Task ValuesThatEqualTheOldDefaults_NobodyChose_AndBecomeUnset()
    {
        await PreviousVersionRowAsync(3, 25, 4096, 300);

        await RunScriptTwiceAsync();

        (await OptionsAsync()).ShouldBe("{}");
    }

    [Theory]
    [InlineData(7, 25, 4096, 300, "maxConcurrentRuns", 7)]
    [InlineData(3, 40, 4096, 300, "maxSteps", 40)]
    [InlineData(3, 25, 8000, 300, "maxOutputTokens", 8000)]
    [InlineData(3, 25, 100, 300, "maxOutputTokens", 256)]
    [InlineData(3, 25, 4096, 600, "maxRunMinutes", 10)]
    [InlineData(3, 25, 4096, 90, "maxRunMinutes", 2)]
    [InlineData(3, 25, 4096, 61, "maxRunMinutes", 2)]
    [InlineData(3, 25, 4096, 10, "maxRunMinutes", 1)]
    [InlineData(3, 25, 4096, 3600, "maxRunMinutes", 60)]
    public async Task AValueSomeoneChose_IsKept_OnlyThatOne_SecondsBecomeMinutesRoundedUp(int concurrent, int turns, int tokens, int seconds, string key, int expected)
    {
        await PreviousVersionRowAsync(concurrent, turns, tokens, seconds);

        await RunScriptTwiceAsync();

        System.Text.Json.Nodes.JsonNode.Parse(await OptionsAsync())!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<int>()).ShouldBe(new Dictionary<string, int> { [key] = expected }, customMessage: "only the setting that was not its old default is kept");
    }

    [Fact]
    public async Task EveryCustomisedValue_IsKept_TogetherAndInTheRangesOfTheNewSettings()
    {
        await PreviousVersionRowAsync(5, 60, 2000, 900);

        await RunScriptTwiceAsync();

        var options = await ParsedAsync();

        (options.MaxConcurrentRuns, options.MaxSteps, options.MaxOutputTokens, options.MaxRunMinutes).ShouldBe((5, 60, 2000, 15));
        AssistantModelOptionCatalog.Validate(options).ShouldBeEmpty();
    }

    [Fact]
    public async Task RunningTheScriptASecondTime_ChangesNothing()
    {
        await PreviousVersionRowAsync(7, 40, 8000, 900);

        await ExecuteAsync(ScriptText());

        var afterOne = await OptionsAsync();

        await ExecuteAsync(ScriptText());

        (await OptionsAsync()).ShouldBe(afterOne);
    }

    [Fact]
    public async Task ASecondRun_DoesNotUndoASettingChangedSinceTheFirst()
    {
        await PreviousVersionRowAsync(7, 40, 4096, 300);
        await ExecuteAsync(ScriptText());
        await ExecuteAsync("UPDATE assistant_model_settings SET options = '{\"maxSteps\":9}'::jsonb WHERE id = 1");

        await ExecuteAsync(ScriptText());

        (await OptionsAsync()).ShouldBe("{\"maxSteps\": 9}", "the person cleared the concurrency and changed the steps: converting the old columns again must not bring 7 and 40 back");
    }

    [Fact]
    public async Task AKeyAlreadyInOptions_WinsOverTheOldColumn()
    {
        await PreviousVersionRowAsync(7, 40, 4096, 300, options: "{\"maxSteps\":12}");

        await ExecuteAsync(ScriptText());

        var options = await ParsedAsync();

        (options.MaxSteps, options.MaxConcurrentRuns).ShouldBe((12, 7));
    }

    [Fact]
    public async Task TheOldColumnsStayInPlace_ReadableAndWritableByAReplicaOfThePreviousVersion()
    {
        await PreviousVersionRowAsync(7, 40, 4096, 300);
        await ExecuteAsync(ScriptText());

        (await ScalarAsync("SELECT concat_ws(',', max_concurrent_conversations, max_turns_per_run, max_output_tokens_per_turn, max_run_duration_seconds) FROM assistant_model_settings")).ShouldBe("3,25,4096,300", "they hold the old defaults once converted, so an old replica keeps running on sensible values");

        await ExecuteAsync("DELETE FROM assistant_model_settings");
        await ExecuteAsync("INSERT INTO assistant_model_settings (id, enabled, format, endpoint, model, api_key, max_concurrent_conversations, max_turns_per_run, max_output_tokens_per_turn, max_run_duration_seconds) VALUES (1, true, 'openai-chat', 'https://a.example', 'm', 'x', 3, 25, 4096, 300)");

        (await OptionsAsync()).ShouldBe("{}", "an INSERT from the previous version knows no options column and still works");
    }

    [Fact]
    public async Task TheCurrentVersionReadsTheRowTheScriptWrote_ThroughTheEntity()
    {
        await PreviousVersionRowAsync(7, 40, 4096, 300);
        await ExecuteAsync(ScriptText());

        var row = await Run<IRepository, AssistantModelSettings>(r => r.QueryNoTracking<AssistantModelSettings>(s => s.Id == 1).SingleAsync());

        AssistantModelOptionsJson.Parse(row.Options).MaxConcurrentRuns.ShouldBe(7);
        AssistantModelOptionCatalog.Resolve(AssistantModelOptionsJson.Parse(row.Options)).MaxSteps.ShouldBe(40);
    }

    [Fact]
    public async Task TheColumnIsJsonb_NotText()
    {
        (await ScalarAsync("SELECT data_type FROM information_schema.columns WHERE table_name = 'assistant_model_settings' AND column_name = 'options'")).ShouldBe("jsonb");
    }
}
