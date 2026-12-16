using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <inheritdoc cref="IAssistantModelStatusReader"/>
public sealed class AssistantModelStatusReader(IRepository repository) : IAssistantModelStatusReader
{
    public async Task<AssistantModelStatus> GetAsync(CancellationToken ct)
    {
        var row = await repository.QueryNoTracking<AssistantModelSettings>(s => s.Id == AssistantModelSettings.SingletonId).Select(s => new { s.Enabled, s.Options, s.AllowLocalEngines, Tested = s.TestedFingerprint != null && s.TestedFingerprint != string.Empty }).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return row == null ? AssistantModelStatus.Off : new AssistantModelStatus(row.Enabled, AssistantModelOptionCatalog.Resolve(AssistantModelOptionsJson.Parse(row.Options)), row.Tested, row.AllowLocalEngines);
    }
}
