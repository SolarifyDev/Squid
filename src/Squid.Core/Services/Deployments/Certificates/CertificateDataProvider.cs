using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Security;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Certificates;

public interface ICertificateDataProvider : IScopedDependency
{
    Task AddCertificateAsync(Persistence.Entities.Deployments.Certificate certificate, bool forceSave = true, CancellationToken cancellationToken = default);

    Task UpdateCertificateAsync(Persistence.Entities.Deployments.Certificate certificate, bool forceSave = true, CancellationToken cancellationToken = default);

    Task DeleteCertificatesAsync(List<Persistence.Entities.Deployments.Certificate> certificates, bool forceSave = true, CancellationToken cancellationToken = default);

    Task<(int count, List<Persistence.Entities.Deployments.Certificate>)> GetCertificatePagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);

    Task<PagedResult<Persistence.Entities.Deployments.Certificate>> GetCertificatePageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default);

    Task<List<Persistence.Entities.Deployments.Certificate>> GetCertificatesByIdsAsync(List<int> ids, CancellationToken cancellationToken);

    Task<Persistence.Entities.Deployments.Certificate> GetCertificateByIdAsync(int certificateId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Owns at-rest protection of a certificate's private-key material —
/// <see cref="Persistence.Entities.Deployments.Certificate.Password"/> (the PFX password) and
/// <see cref="Persistence.Entities.Deployments.Certificate.CertificateData"/> (the PFX/PEM blob),
/// both previously persisted in cleartext (so the PFX password protection was moot). This is the
/// single seam every certificate read and write funnels through (deploy-pipeline client-cert auth
/// via <c>EndpointContextBuilder</c>, the cert-variable expander, the certificate service), so
/// encrypting here covers every consumer transparently — same pattern as
/// <c>DeploymentAccountDataProvider</c> / <c>ExternalFeedDataProvider</c> / <c>VariableDataProvider</c>.
///
/// <para>Read-both / non-breaking: <see cref="IVariableEncryptionService.Encrypt"/> always
/// emits the configured modern envelope (V2 by default, V3 when enabled); <c>Decrypt</c> returns any value lacking
/// an envelope prefix verbatim, so pre-existing plaintext rows still load and upgrade lazily on next save.
/// Reads load tracked (identity-map reuse) then <c>Detach</c> each entity before the in-place
/// decrypt: detaching guarantees a later shared-scope SaveChanges cannot flush the plaintext back,
/// and — unlike a second AsNoTracking instance — frees the identity map so a same-scope
/// create-then-update/delete (as the CRUD tests exercise) does not hit a duplicate-tracking
/// conflict.</para>
/// </summary>
public class CertificateDataProvider(IUnitOfWork unitOfWork, IRepository repository, IAtRestSecretProtector protector, IScopedDbGate dbGate = null) : ICertificateDataProvider
{
    // Parallel targets and variable expansion read certificates through this scope's shared DbContext, so that read goes through the gate.
    private readonly IScopedDbGate _dbGate = dbGate ?? new ScopedDbGate();

    // Scope 0 with a domain-specific Purpose: V2 ignores scope, while V3 binds (Purpose, ScopeId) into HKDF info and AAD.
    private const int SecretKdfScope = 0;

    public async Task AddCertificateAsync(Persistence.Entities.Deployments.Certificate certificate, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        EncryptSecrets(certificate);

        await repository.InsertAsync(certificate, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateCertificateAsync(Persistence.Entities.Deployments.Certificate certificate, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        EncryptSecrets(certificate);

        await repository.UpdateAsync(certificate, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteCertificatesAsync(List<Persistence.Entities.Deployments.Certificate> certificates, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.DeleteAllAsync(certificates, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<(int count, List<Persistence.Entities.Deployments.Certificate>)> GetCertificatePagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = BuildListQuery(spaceId);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        if (pageIndex.HasValue && pageSize.HasValue)
            query = query.Skip((pageIndex.Value - 1) * pageSize.Value).Take(pageSize.Value);

        var certificates = await query.ToListAsync(cancellationToken).ConfigureAwait(false);

        return (count, await DecryptSecretsAsync(certificates).ConfigureAwait(false));
    }

    public async Task<PagedResult<Persistence.Entities.Deployments.Certificate>> GetCertificatePageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = BuildListQuery(spaceId);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var certificates = await query.OrderBy(c => c.Name).ThenBy(c => c.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<Persistence.Entities.Deployments.Certificate> { Items = await DecryptSecretsAsync(certificates).ConfigureAwait(false), TotalCount = totalCount };
    }

    // The space filter every certificate list shares; each list adds only its own ordering and paging.
    private IQueryable<Persistence.Entities.Deployments.Certificate> BuildListQuery(int? spaceId)
    {
        var query = repository.Query<Persistence.Entities.Deployments.Certificate>();

        if (spaceId.HasValue)
            query = query.Where(c => c.SpaceId == spaceId.Value);

        return query;
    }

    public async Task<List<Persistence.Entities.Deployments.Certificate>> GetCertificatesByIdsAsync(List<int> ids, CancellationToken cancellationToken)
    {
        var certificates = await repository.Query<Persistence.Entities.Deployments.Certificate>()
            .Where(c => ids.Contains(c.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return await DecryptSecretsAsync(certificates).ConfigureAwait(false);
    }

    public async Task<Persistence.Entities.Deployments.Certificate> GetCertificateByIdAsync(int certificateId, CancellationToken cancellationToken = default)
    {
        var certificate = await _dbGate.RunAsync(async () => await repository.GetByIdAsync<Persistence.Entities.Deployments.Certificate>(certificateId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

        return await DecryptSecretsAsync(certificate).ConfigureAwait(false);
    }

    internal static readonly EncryptionContext PasswordContext = new(EncryptionPurposes.CertificatePassword, SecretKdfScope);
    internal static readonly EncryptionContext CertificateDataContext = new(EncryptionPurposes.CertificateData, SecretKdfScope);

    // Encrypt the password + the cert blob under distinct purposes so ciphertexts cannot be swapped between columns;
    // Protect is idempotent (null/empty/already-encrypted passes through) so a re-save never double-wraps.
    private void EncryptSecrets(Persistence.Entities.Deployments.Certificate certificate)
    {
        if (certificate == null) return;

        certificate.Password = protector.Protect(certificate.Password, PasswordContext);
        certificate.CertificateData = protector.Protect(certificate.CertificateData, CertificateDataContext);
    }

    private async Task<Persistence.Entities.Deployments.Certificate> DecryptSecretsAsync(Persistence.Entities.Deployments.Certificate certificate)
    {
        if (certificate == null) return certificate;

        // Detach BEFORE the in-place decrypt so the plaintext is never flushed and the identity
        // map is freed (no duplicate-tracking conflict on a same-scope update/delete).
        repository.Detach(certificate);

        // Read-both: a plaintext (unprefixed) value is returned verbatim by Unprotect.
        certificate.Password = await protector.UnprotectAsync(certificate.Password, PasswordContext).ConfigureAwait(false);
        certificate.CertificateData = await protector.UnprotectAsync(certificate.CertificateData, CertificateDataContext).ConfigureAwait(false);

        return certificate;
    }

    private async Task<List<Persistence.Entities.Deployments.Certificate>> DecryptSecretsAsync(List<Persistence.Entities.Deployments.Certificate> certificates)
    {
        foreach (var certificate in certificates)
            await DecryptSecretsAsync(certificate).ConfigureAwait(false);

        return certificates;
    }
}
