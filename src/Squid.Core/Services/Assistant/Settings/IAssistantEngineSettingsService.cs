using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Assistant;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Npgsql;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>
/// The administrator's switch for people's own computers, kept on the settings row but apart from the model connection: this writes only its own column (creating the row, with everything else at its defaults, when nothing was ever saved), and saving the
/// model connection never assigns it.
/// </summary>
public interface IAssistantEngineSettingsService : IScopedDependency
{
    Task<AssistantEngineSettingsDto> GetAsync(CancellationToken ct);

    Task<AssistantEngineSettingsDto> UpdateAsync(UpdateAssistantEngineSettingsCommand command, CancellationToken ct);
}

public sealed class AssistantEngineSettingsService(IUnitOfWork unitOfWork, IRepository repository) : IAssistantEngineSettingsService
{
    public async Task<AssistantEngineSettingsDto> GetAsync(CancellationToken ct)
    {
        var row = await repository.QueryNoTracking<AssistantModelSettings>(s => s.Id == AssistantModelSettings.SingletonId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return new AssistantEngineSettingsDto { AllowLocalEngines = row?.AllowLocalEngines ?? true };
    }

    public async Task<AssistantEngineSettingsDto> UpdateAsync(UpdateAssistantEngineSettingsCommand command, CancellationToken ct)
    {
        var row = await LoadTrackedOrCreateAsync(ct).ConfigureAwait(false);

        row.AllowLocalEngines = command.AllowLocalEngines;

        await SaveChangesAsync(row, ct).ConfigureAwait(false);

        return new AssistantEngineSettingsDto { AllowLocalEngines = command.AllowLocalEngines };
    }

    private async Task<AssistantModelSettings> LoadTrackedOrCreateAsync(CancellationToken ct)
    {
        var row = await repository.Query<AssistantModelSettings>(s => s.Id == AssistantModelSettings.SingletonId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (row != null) return row;

        row = new AssistantModelSettings();

        await repository.InsertAsync(row, ct).ConfigureAwait(false);

        return row;
    }

    private async Task SaveChangesAsync(AssistantModelSettings row, CancellationToken ct)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } })
        {
            repository.Detach(row);

            throw new AssistantModelSettingsConcurrentChangeException();
        }
    }
}
