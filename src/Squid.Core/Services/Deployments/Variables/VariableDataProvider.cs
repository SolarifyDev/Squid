using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Security;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Variables;

public interface IVariableDataProvider : IScopedDependency
{
    Task AddVariablesAsync(int variableSetId, List<Variable> variables, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds variables where sensitive entries whose index is in <paramref name="preEncryptedIndices"/>
    /// already hold a stored ciphertext from this set and are persisted without re-encrypting.
    /// </summary>
    Task AddVariablesAsync(int variableSetId, List<Variable> variables, IReadOnlySet<int> preEncryptedIndices, CancellationToken cancellationToken = default);

    Task DeleteVariablesByVariableSetIdAsync(int variableSetId, CancellationToken cancellationToken = default);

    Task<List<Variable>> GetVariablesByVariableSetIdAsync(int variableSetId, CancellationToken cancellationToken = default);

    /// <summary>Returns the set's variables as stored (without decrypting sensitive values), ordered by sort order then name.</summary>
    Task<List<Variable>> GetStoredVariablesByVariableSetIdAsync(int variableSetId, CancellationToken cancellationToken = default);

    Task<List<Variable>> GetVariablesByVariableSetIdsAsync(List<int> variableSetIds, CancellationToken cancellationToken = default);

    Task AddVariableSetAsync(VariableSet variableSet, bool forceSave = true, CancellationToken cancellationToken = default);

    Task UpdateVariableSetAsync(VariableSet variableSet, bool forceSave = true, CancellationToken cancellationToken = default);

    Task DeleteVariableSetAsync(VariableSet variableSet, bool forceSave = true, CancellationToken cancellationToken = default);

    Task<(int count, List<VariableSet>)> GetVariableSetPagingAsync(VariableSetOwnerType? ownerType = null, int? ownerId = null, int? spaceId = null, string keyword = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);

    Task<PagedResult<VariableSet>> GetVariableSetPageAsync(VariableSetOwnerType? ownerType, int? ownerId, int spaceId, int skip, int take, CancellationToken cancellationToken = default);

    Task<VariableSet> GetVariableSetByIdAsync(int id, CancellationToken cancellationToken);

    Task<VariableSet> GetVariableSetByOwnerAsync(int ownerId, VariableSetOwnerType ownerType, CancellationToken cancellationToken = default);

    Task<List<VariableSet>> GetVariableSetsByOwnerIdsAsync(List<int> ownerIds, VariableSetOwnerType ownerType, CancellationToken cancellationToken = default);

    /// <summary>Every sensitive variable of the sets, by identity and whether it holds a value; values are never read.</summary>
    Task<List<SensitiveVariableSlot>> GetSensitiveVariableSlotsAsync(IReadOnlyCollection<int> variableSetIds, CancellationToken cancellationToken = default);

    /// <summary>Compare-and-set: stores the (already encrypted) value only while the sensitive variable is still empty. Returns the rows written (0 or 1).</summary>
    Task<int> SetSensitiveValueIfEmptyAsync(int variableId, string encryptedValue, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="action"/> holding the row locks of the set and of its variables (in a transaction of its own unless one is
    /// open), so a save that re-inserts the set never works from values another writer (an import's fill) changed but had not committed.
    /// </summary>
    Task<T> ExecuteWithVariableSetLockedAsync<T>(int variableSetId, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken = default);
}

public class VariableDataProvider : IVariableDataProvider
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IRepository _repository;
    private readonly IMapper _mapper;
    private readonly IVariableEncryptionService _encryptionService;
    private readonly IVariableScopeDataProvider _variableScopeDataProvider;
    private readonly IResourceScopeFilter _scopeFilter;

    public VariableDataProvider(IUnitOfWork unitOfWork, IRepository repository, IMapper mapper, IVariableEncryptionService encryptionService, IVariableScopeDataProvider variableScopeDataProvider, IResourceScopeFilter scopeFilter)
    {
        _scopeFilter = scopeFilter;
        _unitOfWork = unitOfWork;
        _repository = repository;
        _mapper = mapper;
        _encryptionService = encryptionService;
        _variableScopeDataProvider = variableScopeDataProvider;
    }

    public Task AddVariablesAsync(int variableSetId, List<Variable> variables, CancellationToken cancellationToken = default)
        => AddVariablesAsync(variableSetId, variables, preEncryptedIndices: null, cancellationToken);

    public async Task AddVariablesAsync(int variableSetId, List<Variable> variables, IReadOnlySet<int> preEncryptedIndices, CancellationToken cancellationToken = default)
    {
        if (variables.Count == 0) return;

        var encryptedVariables = await PrepareVariablesForStorageAsync(variableSetId, variables, preEncryptedIndices, cancellationToken).ConfigureAwait(false);

        foreach (var variable in encryptedVariables)
        {
            variable.VariableSetId = variableSetId;
        }

        await _repository.InsertAllAsync(encryptedVariables, cancellationToken).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < variables.Count; i++)
            variables[i].Id = encryptedVariables[i].Id;
    }

    private async Task<List<Variable>> PrepareVariablesForStorageAsync(
        int variableSetId,
        List<Variable> variables,
        IReadOnlySet<int> preEncryptedIndices,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (preEncryptedIndices == null || preEncryptedIndices.Count == 0)
            return await _encryptionService.EncryptSensitiveVariablesAsync(variables, variableSetId, cancellationToken).ConfigureAwait(false);

        var result = new Variable[variables.Count];
        var toEncryptIndices = new List<int>();
        var toEncrypt = new List<Variable>();

        for (var i = 0; i < variables.Count; i++)
        {
            var variable = variables[i];
            if (preEncryptedIndices.Contains(i) && variable.IsSensitive && VariableEncryptionService.IsModernEnvelope(variable.Value))
            {
                result[i] = VariableEncryptionService.CloneVariable(variable);
            }
            else if (preEncryptedIndices.Contains(i) && variable.IsSensitive && _encryptionService.IsValidEncryptedValue(variable.Value))
            {
                // Legacy V1 (deterministic salt, 10k iterations): decrypt first so the save upgrades it
                // to the active envelope format instead of keeping V1 forever or double-encrypting it.
                var upgraded = VariableEncryptionService.CloneVariable(variable);
                upgraded.Value = _encryptionService.Decrypt(variable.Value, new EncryptionContext(EncryptionPurposes.Variable, variableSetId));
                toEncryptIndices.Add(i);
                toEncrypt.Add(upgraded);
            }
            else
            {
                toEncryptIndices.Add(i);
                toEncrypt.Add(variable);
            }
        }

        if (toEncrypt.Count > 0)
        {
            var encrypted = await _encryptionService.EncryptSensitiveVariablesAsync(toEncrypt, variableSetId, cancellationToken).ConfigureAwait(false);

            for (var i = 0; i < encrypted.Count; i++)
                result[toEncryptIndices[i]] = encrypted[i];
        }

        return [.. result];
    }

    public async Task DeleteVariablesByVariableSetIdAsync(int variableSetId, CancellationToken cancellationToken = default)
    {
        var variables = await _repository.Query<Variable>()
            .Where(v => v.VariableSetId == variableSetId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (variables.Count == 0) return;

        var variableIds = variables.Select(v => v.Id).ToList();
        var scopes = await _variableScopeDataProvider.GetVariableScopesByVariableIdsAsync(variableIds, cancellationToken).ConfigureAwait(false);

        if (scopes.Count > 0)
            await _repository.DeleteAllAsync(scopes, cancellationToken).ConfigureAwait(false);

        await _repository.DeleteAllAsync(variables, cancellationToken).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Variable>> GetVariablesByVariableSetIdAsync(int variableSetId, CancellationToken cancellationToken = default)
    {
        var variables = await GetStoredVariablesByVariableSetIdAsync(variableSetId, cancellationToken).ConfigureAwait(false);

        return await _encryptionService.DecryptSensitiveVariablesAsync(variables, variableSetId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Variable>> GetStoredVariablesByVariableSetIdAsync(int variableSetId, CancellationToken cancellationToken = default)
    {
        return await _repository.QueryNoTracking<Variable>()
            .Where(v => v.VariableSetId == variableSetId)
            .OrderBy(v => v.SortOrder)
            .ThenBy(v => v.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Variable>> GetVariablesByVariableSetIdsAsync(List<int> variableSetIds, CancellationToken cancellationToken = default)
    {
        if (variableSetIds == null || variableSetIds.Count == 0) return [];

        var variables = await _repository.QueryNoTracking<Variable>()
            .Where(v => variableSetIds.Contains(v.VariableSetId))
            .OrderBy(v => v.SortOrder)
            .ThenBy(v => v.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var bySetId = variables.ToLookup(x => x.VariableSetId);
        var ordered = new List<Variable>(variables.Count);

        foreach (var variableSetId in variableSetIds)
            ordered.AddRange(bySetId[variableSetId]);

        return await _encryptionService.DecryptSensitiveVariablesAsync(ordered, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddVariableSetAsync(VariableSet variableSet, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.InsertAsync(variableSet, cancellationToken).ConfigureAwait(false);

        if (forceSave)
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateVariableSetAsync(VariableSet variableSet, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.UpdateAsync(variableSet, cancellationToken).ConfigureAwait(false);

        if (forceSave)
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteVariableSetAsync(VariableSet variableSet, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.DeleteAsync(variableSet, cancellationToken).ConfigureAwait(false);

        if (forceSave)
            await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<(int count, List<VariableSet>)> GetVariableSetPagingAsync(VariableSetOwnerType? ownerType = null, int? ownerId = null, int? spaceId = null, string keyword = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(ownerType, ownerId, spaceId, cancellationToken).ConfigureAwait(false);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        if (pageIndex.HasValue && pageSize.HasValue)
            query = query.Skip((pageIndex.Value - 1) * pageSize.Value).Take(pageSize.Value);

        var results = await query.ToListAsync(cancellationToken).ConfigureAwait(false);

        return (count, results);
    }

    public async Task<PagedResult<VariableSet>> GetVariableSetPageAsync(VariableSetOwnerType? ownerType, int? ownerId, int spaceId, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(ownerType, ownerId, spaceId, cancellationToken).ConfigureAwait(false);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderBy(vs => vs.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<VariableSet> { Items = items, TotalCount = totalCount };
    }

    // The owner, space and role-scope filters every variable set list shares; each list adds only its own ordering and paging.
    private async Task<IQueryable<VariableSet>> BuildListQueryAsync(VariableSetOwnerType? ownerType, int? ownerId, int? spaceId, CancellationToken cancellationToken)
    {
        var query = _repository.Query<VariableSet>(vs => vs.OwnerType != VariableSetOwnerType.Runbook);

        if (ownerType.HasValue)
            query = query.Where(vs => vs.OwnerType == ownerType.Value);

        if (ownerId.HasValue)
            query = query.Where(vs => vs.OwnerId == ownerId.Value);

        if (spaceId.HasValue)
            query = query.Where(vs => vs.SpaceId == spaceId.Value);

        return await _scopeFilter.RestrictAsync(query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<VariableSet> GetVariableSetByIdAsync(int id, CancellationToken cancellationToken)
    {
        return await _repository.Query<VariableSet>(x => x.Id == id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<VariableSet> GetVariableSetByOwnerAsync(int ownerId, VariableSetOwnerType ownerType, CancellationToken cancellationToken = default)
    {
        return await _repository.QueryNoTracking<VariableSet>(vs => vs.OwnerId == ownerId && vs.OwnerType == ownerType)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<VariableSet>> GetVariableSetsByOwnerIdsAsync(List<int> ownerIds, VariableSetOwnerType ownerType, CancellationToken cancellationToken = default)
    {
        return await _repository.QueryNoTracking<VariableSet>(vs => ownerIds.Contains(vs.OwnerId) && vs.OwnerType == ownerType)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<SensitiveVariableSlot>> GetSensitiveVariableSlotsAsync(IReadOnlyCollection<int> variableSetIds, CancellationToken cancellationToken = default)
    {
        if (variableSetIds == null || variableSetIds.Count == 0) return [];

        var setIds = variableSetIds.Distinct().ToList();
        var variables = await _repository.QueryNoTracking<Variable>(v => setIds.Contains(v.VariableSetId) && v.IsSensitive)
            .Select(v => new { v.Id, v.VariableSetId, v.Name, v.Type, HasValue = v.Value != null && v.Value != "" })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var variableIds = variables.Select(v => v.Id).ToList();
        var scopes = await _repository.QueryNoTracking<VariableScope>(s => variableIds.Contains(s.VariableId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var scopesByVariable = scopes.ToLookup(s => s.VariableId);

        return variables.Select(v => new SensitiveVariableSlot(v.Id, v.VariableSetId, VariableIdentity.Of(v.Name, v.Type, scopesByVariable[v.Id].Select(s => (s.ScopeType, s.ScopeValue))), v.HasValue)).ToList();
    }

    public async Task<T> ExecuteWithVariableSetLockedAsync<T>(int variableSetId, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
    {
        if (_repository.Database.CurrentTransaction != null) return await RunLockedAsync(variableSetId, action, cancellationToken).ConfigureAwait(false);

        await using var transaction = await _repository.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var result = await RunLockedAsync(variableSetId, action, cancellationToken).ConfigureAwait(false);

        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return result;
    }

    // A writer that has not committed holds its rows: the lock waits for it, so what is read next is what it wrote. Every writer of a set
    // (a save, an import's fill) locks through here: its variables in id order, then the set, so two writers queue and never deadlock.
    private async Task<T> RunLockedAsync<T>(int variableSetId, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        await _repository.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM variable WHERE variable_set_id = {variableSetId} ORDER BY id FOR UPDATE", cancellationToken).ConfigureAwait(false);
        await _repository.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM variable_set WHERE id = {variableSetId} FOR UPDATE", cancellationToken).ConfigureAwait(false);

        return await action(cancellationToken).ConfigureAwait(false);
    }

    public Task<int> SetSensitiveValueIfEmptyAsync(int variableId, string encryptedValue, CancellationToken cancellationToken = default)
        => _repository.Database.ExecuteSqlInterpolatedAsync($"UPDATE variable SET value = {encryptedValue}, last_modified_date = now() WHERE id = {variableId} AND is_sensitive AND (value IS NULL OR value = '')", cancellationToken);
}
