using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>What a run still needs, as data, so a page shows whatever a run is made of without knowing it beforehand.</summary>
public static class AppSetupChecklist
{
    private static readonly List<string> All = [AppSetupItemCodes.Fetch, AppSetupItemCodes.Prepare, AppSetupItemCodes.Deploy];
    private static readonly List<string> WithoutFetch = All[1..];

    public static List<AppSetupItemDto> Of(AppSetupState state)
    {
        var codes = state.Run.Source == null ? WithoutFetch : All;
        var current = codes.IndexOf(CodeOf(state.Run.Step));

        return codes.Select((code, place) => ItemOf(state, code, place - current)).ToList();
    }

    private static AppSetupItemDto ItemOf(AppSetupState state, string code, int distance) => distance switch
    {
        < 0 => new() { Code = code, State = AppSetupItemState.Done },
        > 0 => new() { Code = code, State = AppSetupItemState.Pending },
        _ => new() { Code = code, State = StateOfCurrent(state), Actions = ActionsOf(state) }
    };

    private static string CodeOf(AppSetupStep step) => step switch
    {
        AppSetupStep.Fetch => AppSetupItemCodes.Fetch,
        AppSetupStep.Verify => AppSetupItemCodes.Deploy,
        _ => AppSetupItemCodes.Prepare
    };

    private static AppSetupItemState StateOfCurrent(AppSetupState state) => state.Run.Status switch
    {
        AppSetupStatus.Succeeded => AppSetupItemState.Done,
        AppSetupStatus.Failed => AppSetupItemState.Failed,
        AppSetupStatus.Cancelled => AppSetupItemState.Cancelled,
        _ => IsPaused(state) ? AppSetupItemState.NeedsPerson : AppSetupItemState.Active
    };

    private static List<string> ActionsOf(AppSetupState state)
    {
        if (AppSetupProjection.IsOver(state.Run.Status) || !CanCancel(state)) return [];

        return IsPaused(state) ? [AppSetupItemActions.OpenTask, AppSetupItemActions.Cancel] : [AppSetupItemActions.Cancel];
    }

    // While the app and its deployment are being made there is nothing yet that could be cancelled, and a deployment that ended or is being cancelled needs no second one.
    private static bool CanCancel(AppSetupState state) => state.Run.Step switch
    {
        AppSetupStep.Fetch or AppSetupStep.Prepare => true,
        AppSetupStep.Verify => state.TaskState is TaskState.Pending or TaskState.Executing or TaskState.Paused,
        _ => false
    };

    private static bool IsPaused(AppSetupState state) => state.Run.Step == AppSetupStep.Verify && state.TaskState == TaskState.Paused;
}
