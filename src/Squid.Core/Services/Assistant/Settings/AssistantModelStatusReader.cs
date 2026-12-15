using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <inheritdoc cref="IAssistantModelStatusReader"/>
public sealed class AssistantModelStatusReader(IRepository repository) : IAssistantModelStatusReader
{
    public async Task<AssistantModelStatus> GetAsync(CancellationToken ct)
    {
        var status = await repository.QueryNoTracking<AssistantModelSettings>(s => s.Id == AssistantModelSettings.SingletonId).Select(s => new AssistantModelStatus(s.Enabled, s.MaxConcurrentConversations, s.TestedFingerprint != null && s.TestedFingerprint != string.Empty)).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return status ?? AssistantModelStatus.Off;
    }
}
