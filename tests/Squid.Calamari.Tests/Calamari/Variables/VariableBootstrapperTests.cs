using System.Diagnostics;
using System.Text;
using Squid.Calamari.Variables;

namespace Squid.Calamari.Tests.Calamari.Variables;

/// <summary>
///  audit follow-up to B.6: Calamari's <c>VariableBootstrapper</c>
/// is the AGENT-SIDE bash export preamble generator (the server-side
/// counterpart is <c>BashRuntimeBundle</c> in Squid.Core). B.6 migrated
/// the server side to single-quote wrapping; this file pins the matching
/// migration on the agent side, closing the same shell-injection class
/// (newline / metacharacter escape) on the parallel code path.
///
/// <para>New contract: every value is wrapped in single quotes; every
/// metacharacter inside the quote is literal; only <c>'</c> itself needs
/// the four-character POSIX idiom <c>'\''</c>. Newlines, tabs, $, `, ",
/// \\, !, # all preserved verbatim — no lossy text-replacement.</para>
/// </summary>
public class VariableBootstrapperTests
{
    [Theory]
    [InlineData("Squid.Action.Script.ScriptBody", "Squid_Action_Script_ScriptBody")]
    [InlineData("Octopus.Action.Script.ScriptBody", "Octopus_Action_Script_ScriptBody")]
    public async Task LongScriptBody_ReplacesInheritedValueWithoutExportingToExternalCommands(string property, string envName)
    {
        if (OperatingSystem.IsWindows()) return;

        var body = "#" + new string('x', 140_000) + "\ntest \"$(/bin/echo squid)\" = \"$APP_NAME\"\n";
        var script = VariableBootstrapper.GenerateRunbookScriptPreamble(new Dictionary<string, string>
        {
            [property] = body,
            ["APP_NAME"] = "squid"
        });
        script.ShouldNotContain($"export {envName}=");

        var output = await RunBashAsync(script + body + $"! /usr/bin/printenv {envName}\nprintf '%s' \"${envName}\"\n", envName);
        output.ShouldBe(body);
    }

    [Theory]
    [InlineData("Squid.Action.Script.ScriptBody", "Squid_Action_Script_ScriptBody")]
    [InlineData("Octopus.Action.Script.ScriptBody", "Octopus_Action_Script_ScriptBody")]
    public async Task SmallScriptBody_RemainsAvailableToExternalCommands(string property, string envName)
    {
        if (OperatingSystem.IsWindows()) return;

        const string body = "echo 'octopus compatibility'";
        var preamble = VariableBootstrapper.GenerateRunbookScriptPreamble(new Dictionary<string, string> { [property] = body });
        (await RunBashAsync(preamble + $"/usr/bin/printenv {envName}\n", envName)).TrimEnd().ShouldBe(body);
    }

    [Theory]
    [InlineData('x', 32768, true)]
    [InlineData('x', 32769, false)]
    [InlineData('é', 16384, true)]
    [InlineData('é', 16385, false)]
    public async Task ScriptPreamble_ExportsAliasesOnlyThrough32KiBOfUtf8(char character, int count, bool exported)
    {
        if (OperatingSystem.IsWindows()) return;

        const string envName = "Squid_Action_Script_ScriptBody";
        var body = new string(character, count);
        var preamble = VariableBootstrapper.GenerateRunbookScriptPreamble(new Dictionary<string, string>
        {
            ["Squid.Action.Script.ScriptBody"] = body
        });

        var check = exported
            ? $"/usr/bin/printenv {envName}\n"
            : $"! /usr/bin/printenv {envName}\nprintf '%s' \"${envName}\"\n";
        (await RunBashAsync(preamble + check, envName)).TrimEnd('\n').ShouldBe(body);
    }

    [Theory]
    [InlineData("Squid_Action_Script_ScriptBody", "Squid_Action_Script_ScriptBody", true)]
    [InlineData("Squid-Action/Script.ScriptBody", "Squid_Action_Script_ScriptBody", false)]
    [InlineData("squid-Action/Script.ScriptBody", "squid_Action_Script_ScriptBody", true)]
    public async Task ScriptPreamble_PreservesOversizedCustomVariableWithAliasLikeName(string customName, string envName, bool customFirst)
    {
        if (OperatingSystem.IsWindows()) return;

        var custom = new KeyValuePair<string, string>(customName, new string('u', 32769));
        var alias = new KeyValuePair<string, string>("Squid.Action.Script.ScriptBody", new string('s', 140_000));
        var preamble = VariableBootstrapper.GenerateRunbookScriptPreamble(customFirst ? [custom, alias] : [alias, custom]);

        (await RunBashAsync(preamble + $"/usr/bin/printenv {envName}\n", envName)).TrimEnd('\n').ShouldBe(custom.Value);
    }

    [Theory]
    [InlineData("Squid_Action_Script_ScriptBody", "Squid.Action.Script.ScriptBody", "Squid_Action_Script_ScriptBody", true)]
    [InlineData("Squid_Action_Script_ScriptBody", "Squid.Action.Script.ScriptBody", "Squid_Action_Script_ScriptBody", false)]
    [InlineData("Squid-Action/Script.ScriptBody", "Squid.Action.Script.ScriptBody", "Squid_Action_Script_ScriptBody", true)]
    [InlineData("Octopus-Action/Script.ScriptBody", "Octopus.Action.Script.ScriptBody", "Octopus_Action_Script_ScriptBody", true)]
    public async Task ScriptPreamble_PreservesOrdinaryVariableWhenShortScriptBodyCollides(
        string customName, string aliasName, string envName, bool customFirst)
    {
        if (OperatingSystem.IsWindows()) return;

        var custom = new KeyValuePair<string, string>(customName, "custom-user-value");
        var alias = new KeyValuePair<string, string>(aliasName, "echo 'short script body'");
        var preamble = VariableBootstrapper.GenerateRunbookScriptPreamble(customFirst ? [custom, alias] : [alias, custom]);

        (await RunBashAsync(preamble + $"/usr/bin/printenv {envName}\n", envName)).TrimEnd('\n').ShouldBe(custom.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryScripts_StillExportLargeBodyToChildProcesses(bool hasRunbookVariable)
    {
        if (OperatingSystem.IsWindows()) return;

        var variables = new VariableSet();
        variables.Set("Squid.Deployment.Id", "Deployments-42");
        if (hasRunbookVariable) variables.Set("Squid.Runbook.Id", "123");
        var body = new string('x', 32769);
        variables.Set("Squid.Action.Script.ScriptBody", body);

        const string name = "Squid_Action_Script_ScriptBody";
        var preamble = VariableBootstrapper.GenerateScriptPreamble(variables);
        (await RunBashAsync(preamble + $"/usr/bin/printenv {name}\n", name)).TrimEnd().ShouldBe(body);
    }

    [Theory]
    [InlineData("Squid.Action.Script.ScriptBody", "Squid_Action_Script_ScriptBody")]
    [InlineData("Octopus-Action/Script.ScriptBody", "Octopus_Action_Script_ScriptBody")]
    public void GeneratePreamble_ExportsOversizedValuesWithoutAliasPolicy(string name, string envName)
    {
        var value = new string('x', 32769);
        VariableBootstrapper.GeneratePreamble(new Dictionary<string, string> { [name] = value })
            .ShouldContain($"export {envName}='{value}'");
    }

    private static async Task<string> RunBashAsync(string script, string inheritedName)
    {
        var start = new ProcessStartInfo("/bin/bash")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false
        };
        start.Environment[inheritedName] = "inherited";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        process.ExitCode.ShouldBe(0, await stderr);
        (await stderr).ShouldBeEmpty();
        return await output;
    }

    [Fact]
    public void GeneratePreamble_ValidVariable_ExportsCorrectly()
    {
        var vars = new Dictionary<string, string> { ["APP_NAME"] = "squid" };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        preamble.ShouldContain("export APP_NAME='squid'");
    }

    [Theory]
    [InlineData("Squid.Action[Deploy].Name")]
    [InlineData("Squid.Step[1].Status")]
    [InlineData("var[0]")]
    public void GeneratePreamble_VariableWithBrackets_IsSkipped(string name)
    {
        var vars = new Dictionary<string, string> { [name] = "value" };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        preamble.ShouldNotContain("export");
        preamble.ShouldNotContain("value");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void GeneratePreamble_EmptyOrNullName_IsSkipped(string name)
    {
        var vars = new List<KeyValuePair<string, string>> { new(name ?? "", "value") };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        preamble.ShouldNotContain("export");
    }

    [Fact]
    public void GeneratePreamble_NameStartingWithDigit_IsSkipped()
    {
        var vars = new Dictionary<string, string> { ["0invalid"] = "value" };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        preamble.ShouldNotContain("export");
    }

    [Theory]
    [InlineData("Squid.Action.Name", "Squid_Action_Name")]
    [InlineData("my-var", "my_var")]
    [InlineData("path/to/var", "path_to_var")]
    public void GeneratePreamble_SanitizesDotsHyphenSlashes(string name, string expectedEnvName)
    {
        var vars = new Dictionary<string, string> { [name] = "test" };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        preamble.ShouldContain($"export {expectedEnvName}='test'");
    }

    [Theory]
    [InlineData("hello\"world", "'hello\"world'")]   // " is literal inside single quotes
    [InlineData("price$5", "'price$5'")]              // $ is literal
    [InlineData("back\\slash", "'back\\slash'")]      // \ is literal
    [InlineData("tick`cmd`", "'tick`cmd`'")]          // ` is literal
    [InlineData("has !bang", "'has !bang'")]          // ! is literal
    [InlineData("has #hash", "'has #hash'")]          // # is literal
    public void GeneratePreamble_ShellMetachars_AllLiteralViaSingleQuoting(string value, string expectedQuoted)
    {
        var vars = new Dictionary<string, string> { ["VAR"] = value };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        preamble.ShouldContain($"export VAR={expectedQuoted}");
    }

    [Theory]
    [InlineData("it's", "'it'\\''s'")]              // POSIX idiom for embedded '
    [InlineData("'", "''\\'''")]
    [InlineData("a'b'c", "'a'\\''b'\\''c'")]
    public void GeneratePreamble_EmbeddedSingleQuote_UsesPosixIdiom(string value, string expectedQuoted)
    {
        var vars = new Dictionary<string, string> { ["VAR"] = value };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        preamble.ShouldContain($"export VAR={expectedQuoted}");
    }

    [Fact]
    public void GeneratePreamble_NewlineInValue_PreservedNotMangled_NoInjection()
    {
        // The actual security regression test: pre-fix this replaced \n
        // with literal "\\n" two-char text — safe but LOSSY, the operator's
        // newline value was mangled. The new single-quote wrapping
        // PRESERVES the real newline character inside the quoted literal,
        // so the variable value round-trips intact AND can't escape the
        // export statement (the closing single-quote is on the line AFTER
        // the embedded newline, so bash treats the whole multi-line span
        // as one literal word).
        var malicious = "value\nrm -rf /tmp/squid-pwned";
        var vars = new Dictionary<string, string> { ["VAR"] = malicious };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        // The quoted form contains the literal newline byte.
        preamble.ShouldContain("export VAR='value\nrm -rf /tmp/squid-pwned'");

        // And the malicious payload is INSIDE the quotes, never standalone.
        var lines = preamble.Split('\n');
        lines.Any(l => l.Trim() == "rm -rf /tmp/squid-pwned").ShouldBeFalse(
            customMessage: "newline-injection regression — the payload escaped the quoted span!");
    }

    [Fact]
    public void GeneratePreamble_MixedValidAndInvalid_OnlyExportsValid()
    {
        var vars = new Dictionary<string, string>
        {
            ["VALID_VAR"] = "good",
            ["Squid.Action[0].Name"] = "bad",
            ["another_valid"] = "also_good"
        };

        var preamble = VariableBootstrapper.GeneratePreamble(vars);

        preamble.ShouldContain("export VALID_VAR='good'");
        preamble.ShouldContain("export another_valid='also_good'");
        preamble.ShouldNotContain("[0]");
    }
}
