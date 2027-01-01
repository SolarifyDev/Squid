using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Services.Security;
using Squid.Core.Services.Security.Redaction;
using Squid.Core.Services.Security.Redaction.Exceptions;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Core.Settings.Publishing;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice.Failures;

internal interface IFailureTextReader : IScopedDependency
{
    /// <summary>
    /// What may be sent about a failed publish: the only way to it, for the person who reads it first and for the server that sends it. Throws <see cref="FailureOutputUnreadableException"/> when the output cannot be cleaned for certain,
    /// or when there is none: a reason without a line to rest on is nothing to ask about.
    /// </summary>
    Task<FailureText> ReadAsync(FailedPublish failed, CancellationToken ct);
}

internal sealed class FailureTextReader(IFailedPublishDataProvider data, IVariableEncryptionService encryption, PackageAdviceSetting setting, PackageReadingSetting reading) : IFailureTextReader
{
    private const string EncryptedPrefix = "SQUID_ENCRYPTED";

    public async Task<FailureText> ReadAsync(FailedPublish failed, CancellationToken ct)
    {
        var output = await data.GetOutputAsync(failed, setting.MaxOutputLinesRead, ct).ConfigureAwait(false);
        var used = await data.GetUsedVariablesAsync(failed, ct).ConfigureAwait(false);
        var now = await data.GetVariablesNowAsync(failed, ct).ConfigureAwait(false);
        var values = await OpenAsync([.. used.Select(Row), .. now], ct).ConfigureAwait(false);

        var text = new FailureText(Clean(failed, used, output, values, ct));

        return text.Parts.Output.Count > 0 ? text : throw new FailureOutputUnreadableException();
    }

    private FailureParts Clean(FailedPublish failed, List<VariableDto> used, List<string> output, List<KnownValue> values, CancellationToken ct)
    {
        var there = used.Where(v => AppliesIn(v, failed.EnvironmentId)).ToList();
        var facts = AdvicePrompt.FactLines(PackageFactsJson.Deserialize(failed.Package.Facts) ?? new PackageFacts());

        try
        {
            var secrets = new FailureSecrets(values);

            List<string> Cleaned(IEnumerable<string> lines, int maxLines, int maxBytes) => OutputCleaner.LastOf(OutputCleaner.Clean(lines, secrets, reading.MaxTimePerFile, ct), maxLines, maxBytes);

            string CleanedLine(string line) => Cleaned([line], 1, setting.MaxOutputBytes).SingleOrDefault();

            return new FailureParts(failed.Code, CleanedLine(failed.Detail), CleanedLine(InputOf(there, PlanInputNames.ContainerPort)), CleanedLine(InputOf(there, PlanInputNames.HealthPath)), NamesOf(there),
                Cleaned(facts, setting.MaxFactLines, setting.MaxOutputBytes), Cleaned(EndOf(output), setting.MaxOutputLines, setting.MaxOutputBytes));
        }
        catch (Exception ex) when (ex is RedactionTimedOutException or RegexMatchTimeoutException)
        {
            throw new FailureOutputUnreadableException();
        }
    }

    // Whole lines, and far more than are sent, so a key of many lines is seen from where it begins.
    private IEnumerable<string> EndOf(List<string> output)
    {
        var length = 0;

        return output.AsEnumerable().Reverse().TakeWhile(line => (length += line?.Length ?? 0) <= setting.MaxOutputCharactersRead).Reverse().ToList();
    }

    // A value nobody can open is one nobody can look for: then nothing is shown. Why is not said to anybody, only that it is so.
    private async Task<List<KnownValue>> OpenAsync(List<Variable> rows, CancellationToken ct)
    {
        List<Variable> open;

        try
        {
            open = await encryption.DecryptSensitiveVariablesAsync(rows.DistinctBy(r => (r.VariableSetId, r.Name, r.Value, r.IsSensitive)).ToList(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning("Package advice: a variable could not be decrypted ({Failure}), so no output is shown or sent", ex.GetType().Name);

            throw new FailureOutputUnreadableException();
        }

        if (open.Exists(v => v.Value?.StartsWith(EncryptedPrefix, StringComparison.Ordinal) == true)) throw new FailureOutputUnreadableException();

        return open.Where(IsOfAPerson).Select(v => new KnownValue(AppVariableNames.Parse(v.Name).Variable ?? v.Name, v.Value, v.IsSensitive)).ToList();
    }

    // The port and the page are said on purpose. They are no secret, or they would not be stored as they are.
    private static bool IsOfAPerson(Variable variable) => variable.IsSensitive || !variable.Name.StartsWith(PlanInputVariables.Prefix, StringComparison.OrdinalIgnoreCase);

    private static Variable Row(VariableDto variable) => new() { VariableSetId = variable.VariableSetId, Name = variable.Name, Value = variable.Value, IsSensitive = variable.IsSensitive };

    // One that somebody marked as sensitive is not said, not even that there is one: its row holds the encrypted value.
    private static string InputOf(IEnumerable<VariableDto> variables, string input)
    {
        var value = variables.FirstOrDefault(v => !v.IsSensitive && string.Equals(v.Name, PlanInputVariables.Name(input), StringComparison.OrdinalIgnoreCase))?.Value;

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    // As the app can read them, so nothing else can be written in their place. One of a part is named once.
    private static List<string> NamesOf(IEnumerable<VariableDto> variables) => variables.Select(v => AppVariableNames.Parse(v.Name).Variable).Where(AdviceProposalCheck.IsVariableName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    private static bool AppliesIn(VariableDto variable, int environmentId)
    {
        var environments = (variable.Scopes ?? []).Where(s => s.ScopeType == VariableScopeType.Environment).ToList();

        return environments.Count == 0 || environments.Exists(s => s.ScopeValue == environmentId.ToString(CultureInfo.InvariantCulture));
    }
}
