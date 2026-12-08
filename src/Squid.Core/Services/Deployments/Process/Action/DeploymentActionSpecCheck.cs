using System.Text.RegularExpressions;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Process.Action;

/// <summary>
/// The spec validator (<see cref="IActionPropertiesValidator"/>) applied to the actions a step write carries, by who calls. An AI agent's own
/// call is refused on any issue it introduces, before anything is written; its bool and enum values are matched ignoring case and stored in the
/// declared spelling. Anyone else's write, and every message a handler sends in turn (an import's step writes), is saved as it always was, its
/// issues logged and answered as warnings. Either way an alias type is stored as its canonical type.
/// </summary>
public interface IDeploymentActionSpecCheck : IScopedDependency
{
    /// <summary>Whether <paramref name="message"/> is an AI agent's own call: the caller is an AI agent and it is the call submitted, not one a handler sends in turn.</summary>
    bool IsAgentCall(object message);

    /// <summary>For an AI agent's own <paramref name="message"/>, every refusing issue of every action as a field error named <c>{prefix}[i].{field}</c>; for anything else, none.</summary>
    IReadOnlyList<SquidFieldError> AgentErrors(object message, IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions, string prefix);

    /// <summary>
    /// The refusing issues of an AI agent's replacement of step <paramref name="stepId"/>'s actions, minus those an action already had as stored
    /// (the same key with the same message, on the stored action of the same id, or at the same position when no action names an id): an agent
    /// sending back a step a person made is only refused for what it changes. The caller decides that the call is an agent's.
    /// </summary>
    Task<IReadOnlyList<SquidFieldError>> AgentErrorsAsync(int stepId, IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions, string prefix, CancellationToken ct);

    /// <summary>
    /// Replaces each alias action type by its canonical type and, for an AI agent's call, each bool and enum value by its declared spelling; then
    /// returns what still does not match the specs as logged warnings, null when nothing.
    /// </summary>
    IReadOnlyList<SquidWarning> PrepareForSave(IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions, string prefix, bool agentCall);
}

public sealed class DeploymentActionSpecCheck(IActionPropertiesValidator validator, ICallerOriginAccessor origin, IAgentCallContext callContext, IDeploymentActionDataProvider actionData, IDeploymentActionPropertyDataProvider actionPropertyData) : IDeploymentActionSpecCheck
{
    public bool IsAgentCall(object message) => origin.IsAiAgent && message != null && callContext.IsSubmitted(message);

    public IReadOnlyList<SquidFieldError> AgentErrors(object message, IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions, string prefix)
    {
        if (!IsAgentCall(message)) return [];

        return Shown(Issues(actions, prefix, ignoreValueCase: true).Where(i => !i.Issue.Advisory)).Select(ToError).ToList();
    }

    public async Task<IReadOnlyList<SquidFieldError>> AgentErrorsAsync(int stepId, IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions, string prefix, CancellationToken ct)
    {
        var stored = await StoredActionsAsync(stepId, ct).ConfigureAwait(false);
        var errors = new List<SquidFieldError>();

        for (var i = 0; i < (actions?.Count ?? 0); i++)
        {
            if (actions[i] == null) continue;

            var tolerated = StoredIssues(StoredFor(actions, i, stored));

            errors.AddRange(Shown(ActionIssues(actions[i], i, prefix, ignoreValueCase: true).Where(x => !x.Issue.Advisory && !tolerated.Contains(Identity(x.Issue)))).Select(ToError));
        }

        return errors;
    }

    public IReadOnlyList<SquidWarning> PrepareForSave(IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions, string prefix, bool agentCall)
    {
        CanonicalizeTypes(actions);

        if (agentCall) CanonicalizeValueSpellings(actions);

        var warnings = Shown(Issues(actions, prefix, agentCall)).Select(i => new SquidWarning(i.Field, i.Issue.Key, i.Issue.Message)).ToList();

        foreach (var warning in warnings)
            Log.Information("Saving step action {Field} with a spec warning for {Key}: {Warning}", warning.Field, warning.Key, warning.Message);

        return warnings.Count == 0 ? null : warnings;
    }

    // ── Issues ──────────────────────────────────────────────────────────────

    private IEnumerable<(string Field, ActionPropertyIssue Issue)> Issues(IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions, string prefix, bool ignoreValueCase)
    {
        for (var i = 0; i < (actions?.Count ?? 0); i++)
        {
            if (actions[i] == null) continue;

            foreach (var issue in ActionIssues(actions[i], i, prefix, ignoreValueCase)) yield return issue;
        }
    }

    private IEnumerable<(string Field, ActionPropertyIssue Issue)> ActionIssues(CreateOrUpdateDeploymentActionModel action, int index, string prefix, bool ignoreValueCase) => validator.Validate(action.ActionType, action.Properties, ignoreValueCase).Select(issue => ($"{prefix}[{index}].{issue.Field}", issue));

    /// <summary>The most issues answered for one property value (a JSON value's schema issues): enough to fix it in one round without flooding the answer.</summary>
    internal const int MaxIssuesPerValue = 10;

    // Applied after tolerance, so what is tolerated is decided over every issue, not over a capped list.
    private static IEnumerable<(string Field, ActionPropertyIssue Issue)> Shown(IEnumerable<(string Field, ActionPropertyIssue Issue)> issues)
    {
        var shown = new Dictionary<string, int>();

        foreach (var issue in issues)
        {
            if (!issue.Field.EndsWith(".PropertyValue", StringComparison.Ordinal) || (shown[issue.Field] = shown.GetValueOrDefault(issue.Field) + 1) <= MaxIssuesPerValue) yield return issue;
        }
    }

    /// <summary>
    /// What makes two issues the same issue: the key and the message with the array indices of its JSON pointer left out, so containers or
    /// ports an agent only reordered keep the issues they had (<c>/0/Ports/1/value</c> and <c>/1/Ports/0/value</c> are one issue).
    /// </summary>
    internal static (string Key, string Message) Identity(ActionPropertyIssue issue) => (issue.Key, ArrayIndex.Replace(issue.Message ?? string.Empty, "/*"));

    private static readonly Regex ArrayIndex = new(@"/\d+(?=[/:])", RegexOptions.Compiled);

    private static SquidFieldError ToError((string Field, ActionPropertyIssue Issue) issue) => new(issue.Field, issue.Issue.Message);

    // ── Stored actions ──────────────────────────────────────────────────────

    private sealed record StoredAction(int Id, string ActionType, List<ActionPropertyModel> Properties);

    private async Task<List<StoredAction>> StoredActionsAsync(int stepId, CancellationToken ct)
    {
        var stored = new List<StoredAction>();

        foreach (var action in await actionData.GetDeploymentActionsByStepIdAsync(stepId, ct).ConfigureAwait(false))
        {
            var properties = await actionPropertyData.GetDeploymentActionPropertiesByActionIdAsync(action.Id, ct).ConfigureAwait(false);

            stored.Add(new StoredAction(action.Id, action.ActionType, properties.Select(p => new ActionPropertyModel { PropertyName = p.PropertyName, PropertyValue = p.PropertyValue }).ToList()));
        }

        return stored;
    }

    // The stored action an incoming one replaces, as the step service matches them: by id, or by position when no incoming action names an id.
    private static StoredAction StoredFor(IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions, int index, List<StoredAction> stored)
    {
        if (actions[index].Id is > 0) return stored.FirstOrDefault(s => s.Id == actions[index].Id);

        return actions.Any(a => a?.Id is > 0) || index >= stored.Count ? null : stored[index];
    }

    private HashSet<(string Key, string Message)> StoredIssues(StoredAction stored)
    {
        if (stored == null) return [];

        return validator.Validate(stored.ActionType, stored.Properties, ignoreValueCase: true).Select(Identity).ToHashSet();
    }

    // ── Canonical forms ─────────────────────────────────────────────────────

    private void CanonicalizeTypes(IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions)
    {
        foreach (var action in actions?.Where(a => a != null) ?? [])
            action.ActionType = validator.CanonicalType(action.ActionType);
    }

    private void CanonicalizeValueSpellings(IReadOnlyList<CreateOrUpdateDeploymentActionModel> actions)
    {
        foreach (var action in actions?.Where(a => a != null) ?? [])
            validator.CanonicalizeValueSpelling(action.ActionType, action.Properties);
    }
}
