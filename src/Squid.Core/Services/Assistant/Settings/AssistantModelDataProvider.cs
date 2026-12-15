using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Core.Services.Security;

namespace Squid.Core.Services.Assistant.Settings;

public class AssistantModelDataProvider(IUnitOfWork unitOfWork, IRepository repository, IAtRestSecretProtector protector) : IAssistantModelDataProvider
{
    internal static readonly EncryptionContext SecretContext = new(EncryptionPurposes.AssistantModel, 0);

    public async Task<AssistantModelSettings> GetAsync(CancellationToken ct)
    {
        var row = await repository.QueryNoTracking<AssistantModelSettings>(s => s.Id == AssistantModelSettings.SingletonId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (row == null) return null;

        row.ApiKey = await UnprotectAsync(row.ApiKey).ConfigureAwait(false);
        row.TestedFingerprint = await UnprotectAsync(row.TestedFingerprint).ConfigureAwait(false);

        return row;
    }

    public async Task SaveAsync(AssistantModelSettings settings, CancellationToken ct)
    {
        var row = await LoadTrackedOrCreateAsync(ct).ConfigureAwait(false);

        Assign(row, settings);

        await SaveChangesAsync(row, ct).ConfigureAwait(false);
    }

    public async Task RecordTestPassedAsync(string fingerprint, CancellationToken ct)
    {
        var row = await LoadTrackedOrCreateAsync(ct).ConfigureAwait(false);

        row.TestedFingerprint = protector.Protect(fingerprint, SecretContext);
        row.TestedDate = DateTimeOffset.UtcNow;

        await SaveChangesAsync(row, ct).ConfigureAwait(false);
    }

    // Only the settings are assigned (never the fingerprint), so EF writes only those columns and a save cannot undo a test that passed meanwhile.
    private void Assign(AssistantModelSettings row, AssistantModelSettings settings)
    {
        row.Enabled = settings.Enabled;
        row.Format = settings.Format;
        row.Endpoint = settings.Endpoint;
        row.Model = settings.Model;
        row.ApiKey = protector.Protect(settings.ApiKey, SecretContext);
        row.MaxConcurrentConversations = settings.MaxConcurrentConversations;
        row.MaxTurnsPerRun = settings.MaxTurnsPerRun;
        row.MaxOutputTokensPerTurn = settings.MaxOutputTokensPerTurn;
        row.MaxRunDurationSeconds = settings.MaxRunDurationSeconds;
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
        catch (Exception ex) when (IsRace(ex))
        {
            repository.Detach(row);

            throw new AssistantModelSettingsConcurrentChangeException();
        }
    }

    private static bool IsRace(Exception ex) => ex is DbUpdateConcurrencyException || ex is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } };

    private async Task<string> UnprotectAsync(string value) => string.IsNullOrEmpty(value) ? value : await protector.UnprotectAsync(value, SecretContext).ConfigureAwait(false);
}
