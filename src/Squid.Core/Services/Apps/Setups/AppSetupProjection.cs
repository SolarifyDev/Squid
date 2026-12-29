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
        MachineId = state.Run.MachineId,
        Status = state.Run.Status,
        Step = state.Run.Step,
        TaskId = state.Attempt?.TaskId,
        DeploymentId = state.Attempt?.DeploymentId,
        ResultCode = state.Run.ResultCode,
        ResultDetail = state.Run.ResultDetail,
        Items = AppSetupChecklist.Of(state),
        CreatedDate = state.Run.CreatedDate,
        FinishedDate = state.Run.FinishedDate
    };
}
