using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Sources;

namespace Squid.Core.Services.Security.Rewrap;

public sealed class AppSourceTokenAtRestRewrapTarget(IRepository repository, IVariableEncryptionService encryptionService) : IAtRestRewrapTarget
{
    public string Name => "app_source.protected_access_token";

    public Task<AtRestRewrapTargetResult> RewrapAsync(int maxBatches, TimeSpan batchDelay, CancellationToken cancellationToken = default)
        => ProtectorColumnRewrapHelper.RewrapColumnAsync<AppSource>(Name, repository, encryptionService, AppSourceTokens.Context, s => new RewrapColumnRow { Id = s.Id, Value = s.ProtectedAccessToken }, CompareAndSetAsync, maxBatches, batchDelay, cancellationToken);

    private Task<int> CompareAndSetAsync(int id, string oldValue, string newValue, CancellationToken ct)
        => repository.ExecuteUpdateAsync<AppSource>(s => s.Id == id && s.ProtectedAccessToken == oldValue, s => s.SetProperty(x => x.ProtectedAccessToken, newValue), ct);
}
