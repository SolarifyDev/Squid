using Squid.Core.Persistence.Entities.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Apps.Setups;

public static class AppSetupProjection
{
    public static bool IsOver(AppSetupStatus status) => status is AppSetupStatus.Succeeded or AppSetupStatus.Failed or AppSetupStatus.Cancelled;

    public static AppSetupDto Describe(AppSetupState state) => new()
    {
        Id = state.Run.Id,
        ProjectId = state.Run.ProjectId,
        Name = state.Run.Name,
        PackageId = state.Run.PackageId,
        Version = state.Run.Version,
        CopiedFrom = state.Run.CopiedFrom,
        Source = AppSetupSources.Read(state.Run.Source),
        MachineId = state.Run.MachineId,
        Status = state.Run.Status,
        Step = state.Run.Step,
        TaskId = state.Attempt?.TaskId,
        DeploymentId = state.Attempt?.DeploymentId,
        ResultCode = IsOver(state.Run.Status) ? state.Run.ResultCode : null,
        ResultDetail = IsOver(state.Run.Status) ? state.Run.ResultDetail : null,
        Items = AppSetupChecklist.Of(state),
        Repairs = RepairsOf(state),
        CreatedDate = state.Run.CreatedDate,
        FinishedDate = state.Run.FinishedDate
    };

    // Each goes with the publish it was made for, and its reason with the one before. Of a run that is over only those that were published: the others changed nothing.
    private static List<AppSetupRepairDto> RepairsOf(AppSetupState state)
    {
        var repairs = state.Attempts.Zip(state.Attempts.Skip(1)).Where(a => a.Second.Changed != null && (a.Second.DeploymentId != null || !IsOver(state.Run.Status))).Select(a => new AppSetupRepairDto { Code = a.First.ResultCode, Changed = a.Second.Changed, From = a.Second.ChangedFrom, To = a.Second.ChangedTo }).ToList();

        return repairs.Count == 0 ? null : repairs;
    }
}
