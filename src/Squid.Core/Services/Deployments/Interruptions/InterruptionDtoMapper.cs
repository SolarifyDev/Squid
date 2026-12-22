using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Teams;
using Squid.Message.Enums.Deployments;
using Squid.Message.Json;
using Squid.Message.Models.Deployments.Interruption;

namespace Squid.Core.Services.Deployments.Interruptions;

/// <summary>An interruption as every interruption read shows it, with what the caller may do about it.</summary>
public static class InterruptionDtoMapper
{
    public static InterruptionDto ToDto(DeploymentInterruption interruption, InterruptionAccess access) => WithFormText(new InterruptionDto
    {
        Id = interruption.Id,
        ServerTaskId = interruption.ServerTaskId,
        InterruptionType = interruption.InterruptionType,
        StepName = interruption.StepName,
        ActionName = interruption.ActionName,
        MachineName = interruption.MachineName,
        Form = interruption.FormJson != null ? JsonSerializer.Deserialize<InterruptionForm>(interruption.FormJson, SquidJsonDefaults.CaseInsensitive) : null,
        ResponsibleUserId = interruption.ResponsibleUserId,
        ResponsibleTeamIds = interruption.ResponsibleTeamIds,
        CanTakeResponsibility = access != InterruptionAccess.Denied,
        IsAdministratorOverride = access == InterruptionAccess.AdministratorOverride,
        IsPending = interruption.Resolution == null,
        CreatedDate = interruption.CreatedDate
    });

    // What the form says and offers, read off its controls: every paragraph is something the person is told, every button an answer.
    private static InterruptionDto WithFormText(InterruptionDto dto)
    {
        if (dto.Form == null) return dto;

        var controls = dto.Form.Elements.Select(e => e.Control).ToList();

        dto.Instructions = string.Join("\n\n", controls.OfType<ParagraphControl>().Select(p => p.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        dto.Options = controls.OfType<SubmitButtonGroupControl>().SelectMany(b => b.Buttons).ToList();

        return dto;
    }

    /// <summary>The teams the interruption names as responsible, by id with their names (a team since deleted is named by its id); null when it names none.</summary>
    public static List<InterruptionTeamDto> ResponsibleTeamsOf(DeploymentInterruption interruption, IReadOnlyDictionary<int, string> teamNames)
    {
        var teams = TeamIdParser.ParseCsv(interruption.ResponsibleTeamIds).Select(id => new InterruptionTeamDto { Id = id, Name = teamNames.GetValueOrDefault(id) ?? $"Team {id}" }).ToList();

        return teams.Count == 0 ? null : teams;
    }
}
