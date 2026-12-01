using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums.Deployments;
using Squid.Message.Json;
using Squid.Message.Models.Deployments.Interruption;

namespace Squid.Core.Services.Deployments.Interruptions;

/// <summary>An interruption as every interruption read shows it, with what the caller may do about it.</summary>
public static class InterruptionDtoMapper
{
    public static InterruptionDto ToDto(DeploymentInterruption interruption, InterruptionAccess access) => new()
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
    };
}
