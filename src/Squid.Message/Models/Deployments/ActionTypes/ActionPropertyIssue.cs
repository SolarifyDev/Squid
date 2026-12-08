namespace Squid.Message.Models.Deployments.ActionTypes;

/// <summary>
/// One way an action disagrees with its type's spec. <see cref="Field"/> is relative to the action, in the shape a validation failure names a
/// field: <c>ActionType</c>, <c>Properties</c> (a required key is missing) or <c>Properties[2].PropertyName</c> / <c>Properties[2].PropertyValue</c>.
/// </summary>
public record ActionPropertyIssue
{
    public string Field { get; init; }

    /// <summary>The property key the issue is about; null when it is about the action type.</summary>
    public string Key { get; init; }

    public string Message { get; init; }

    /// <summary>True when the issue never refuses a call, not even an AI agent's: the value could not be checked (it is too large to parse).</summary>
    public bool Advisory { get; init; }
}
