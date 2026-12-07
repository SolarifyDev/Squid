using System.Text.Json.Serialization;
using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Deployments.Interruption;

public class InterruptionDto
{
    public int Id { get; set; }
    public int ServerTaskId { get; set; }
    public InterruptionType InterruptionType { get; set; }
    public string StepName { get; set; }
    public string ActionName { get; set; }
    public string MachineName { get; set; }
    public InterruptionForm Form { get; set; }
    public string ResponsibleUserId { get; set; }
    public string ResponsibleTeamIds { get; set; }
    public bool CanTakeResponsibility { get; set; }

    /// <summary>True when the current user may act only through the administrator approval override (not a member of any responsible team).</summary>
    public bool IsAdministratorOverride { get; set; }
    public bool IsPending { get; set; }
    public DateTimeOffset CreatedDate { get; set; }

    /// <summary>What the form tells the person (its paragraphs: a manual intervention's instructions, a failure's guidance); absent without a form.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Instructions { get; set; }

    /// <summary>The answers the form offers (its buttons: <c>Proceed</c>, <c>Abort</c>, <c>Retry</c>…); absent without a form.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Options { get; set; }

    /// <summary>
    /// The teams whose members may answer it, by id and name (the paged task read names them); absent when it names none, so anyone allowed to answer
    /// interruptions in the space may.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<InterruptionTeamDto> ResponsibleTeams { get; set; }
}

public class InterruptionTeamDto
{
    public int Id { get; set; }

    public string Name { get; set; }
}
