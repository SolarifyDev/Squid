using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.OctopusImport;
using Squid.Message.Models.OctopusImport;

namespace Squid.Core.Services.OctopusImport;

/// <summary>A session as its owner reads it in its space. The owner is part of the key, so nobody is ever answered with what somebody else may read.</summary>
public sealed record OctopusImportPulseKey(Guid SessionId, int SpaceId, int OwnerUserId);

/// <summary>The look at an import session that every call of its owner waiting for it on this server shares.</summary>
public interface IOctopusImportPulses
{
    /// <summary>The session as read after this call was made.</summary>
    Task<OctopusImportSessionDto> ReadAsync(OctopusImportPulseKey key, CancellationToken ct);
}

public sealed class OctopusImportPulses : IOctopusImportPulses, ISingletonDependency
{
    private readonly ILifetimeScope _services;
    private readonly SharedReads<OctopusImportPulseKey, OctopusImportSessionDto> _reads;

    public OctopusImportPulses(ILifetimeScope services, OctopusImportWaitSetting setting)
    {
        _services = services;
        _reads = new SharedReads<OctopusImportPulseKey, OctopusImportSessionDto>(ReadOnceAsync, () => TimeSpan.FromMilliseconds(setting.ReadGapMilliseconds));
    }

    public Task<OctopusImportSessionDto> ReadAsync(OctopusImportPulseKey key, CancellationToken ct) => _reads.ReadAsync(key, ct);

    // The same read, with the same refusal of everybody but the owner, as the session's status.
    private async Task<OctopusImportSessionDto> ReadOnceAsync(OctopusImportPulseKey key)
    {
        await using var scope = _services.BeginLifetimeScope(builder => builder.RegisterInstance<ICurrentUser>(new OctopusImportSessionOwner(key.OwnerUserId)));

        return await scope.Resolve<IOctopusImportSessionService>().GetSessionAsync(key.SessionId, key.SpaceId, CancellationToken.None).ConfigureAwait(false);
    }
}
