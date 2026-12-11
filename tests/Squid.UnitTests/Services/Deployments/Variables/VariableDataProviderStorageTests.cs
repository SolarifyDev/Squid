using System.Collections.Generic;
using System.Linq;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Security;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Deployments.Variables;

public class VariableDataProviderStorageTests
{
    private const int SetId = 42;

    [Fact]
    public async Task AddVariables_PreEncryptedValidCiphertexts_ArePersistedVerbatimWithoutReEncrypting()
    {
        var (provider, encryption, inserted) = BuildProvider();
        var variables = Enumerable.Range(0, 30)
            .Select(i => new Variable { Name = $"Existing.{i}", Type = VariableType.Password, IsSensitive = true, Value = $"SQUID_ENCRYPTED_V2:stored-{i}" })
            .Append(new Variable { Name = "AddedSecret", Type = VariableType.Password, IsSensitive = true, Value = "brand-new" })
            .Append(new Variable { Name = "Plain", Type = VariableType.String, IsSensitive = false, Value = "hello" })
            .ToList();
        var preEncrypted = new HashSet<int>(Enumerable.Range(0, 30));

        await provider.AddVariablesAsync(SetId, variables, preEncrypted, CancellationToken.None);

        inserted.Count.ShouldBe(32);
        inserted.Take(30).Select(v => v.Value).ShouldBe(Enumerable.Range(0, 30).Select(i => $"SQUID_ENCRYPTED_V2:stored-{i}"));
        inserted[30].Value.ShouldBe("SQUID_ENCRYPTED_V2:enc(brand-new)");
        inserted[31].Value.ShouldBe("hello");
        variables.Select(v => v.Id).ShouldBe(Enumerable.Range(1000, 32));
        encryption.Verify(e => e.EncryptSensitiveVariablesAsync(
            It.Is<List<Variable>>(list => list.Count == 2 && list[0].Name == "AddedSecret" && list[1].Name == "Plain"),
            SetId,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddVariables_ClientSuppliedEnvelopeNotMarkedPreEncrypted_IsEncryptedInsteadOfStoredVerbatim()
    {
        var (provider, encryption, inserted) = BuildProvider();
        var variables = new List<Variable>
        {
            new() { Name = "Restored", Type = VariableType.Password, IsSensitive = true, Value = "SQUID_ENCRYPTED_V2:from-db" },
            new() { Name = "Planted", Type = VariableType.Password, IsSensitive = true, Value = "SQUID_ENCRYPTED_V2:from-client" }
        };

        await provider.AddVariablesAsync(SetId, variables, new HashSet<int> { 0 }, CancellationToken.None);

        inserted[0].Value.ShouldBe("SQUID_ENCRYPTED_V2:from-db");
        inserted[1].Value.ShouldBe("SQUID_ENCRYPTED_V2:enc(SQUID_ENCRYPTED_V2:from-client)");
        encryption.Verify(e => e.EncryptSensitiveVariablesAsync(
            It.Is<List<Variable>>(list => list.Count == 1 && list[0].Name == "Planted"),
            SetId,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddVariables_PreEncryptedIndexContainingLegacyPlaintext_IsEncryptedAsDefenseInDepth()
    {
        var (provider, encryption, inserted) = BuildProvider();
        var variables = new List<Variable>
        {
            new() { Name = "LegacyPlain", Type = VariableType.Password, IsSensitive = true, Value = "unencrypted-legacy" }
        };

        await provider.AddVariablesAsync(SetId, variables, new HashSet<int> { 0 }, CancellationToken.None);

        inserted.Single().Value.ShouldBe("SQUID_ENCRYPTED_V2:enc(unencrypted-legacy)");
        encryption.Verify(e => e.EncryptSensitiveVariablesAsync(
            It.Is<List<Variable>>(list => list.Count == 1 && list[0].Name == "LegacyPlain"),
            SetId,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddVariables_AllVariablesPreEncrypted_DoesNotInvokeEncryption()
    {
        var (provider, encryption, inserted) = BuildProvider();
        var variables = new List<Variable>
        {
            new() { Name = "SecretA", Type = VariableType.Password, IsSensitive = true, Value = "SQUID_ENCRYPTED_V2:a" },
            new() { Name = "SecretB", Type = VariableType.Password, IsSensitive = true, Value = "SQUID_ENCRYPTED:b" }
        };

        await provider.AddVariablesAsync(SetId, variables, new HashSet<int> { 0, 1 }, CancellationToken.None);

        inserted.Select(v => v.Value).ShouldBe(["SQUID_ENCRYPTED_V2:a", "SQUID_ENCRYPTED:b"]);
        encryption.Verify(e => e.EncryptSensitiveVariablesAsync(
            It.IsAny<List<Variable>>(),
            It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private static (VariableDataProvider Provider, Mock<IVariableEncryptionService> Encryption, List<Variable> Inserted) BuildProvider()
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository>();
        var encryption = new Mock<IVariableEncryptionService>();
        var inserted = new List<Variable>();

        encryption.Setup(e => e.IsValidEncryptedValue(It.IsAny<string>()))
            .Returns<string>(v => !string.IsNullOrEmpty(v) && (v.StartsWith("SQUID_ENCRYPTED_V2:", StringComparison.Ordinal) || v.StartsWith("SQUID_ENCRYPTED:", StringComparison.Ordinal)));

        encryption.Setup(e => e.EncryptSensitiveVariablesAsync(It.IsAny<List<Variable>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<Variable> vars, int _, CancellationToken _) => vars.Select(v => new Variable
            {
                Id = v.Id,
                VariableSetId = v.VariableSetId,
                Name = v.Name,
                Type = v.Type,
                IsSensitive = v.IsSensitive,
                SortOrder = v.SortOrder,
                Value = v.IsSensitive && !string.IsNullOrEmpty(v.Value) ? $"SQUID_ENCRYPTED_V2:enc({v.Value})" : v.Value
            }).ToList());

        repository.Setup(r => r.InsertAllAsync(It.IsAny<IEnumerable<Variable>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Variable>, CancellationToken>((vars, _) =>
            {
                var nextId = 1000;
                foreach (var variable in vars)
                {
                    variable.Id = nextId++;
                    inserted.Add(variable);
                }
            })
            .Returns(Task.CompletedTask);

        unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var provider = new VariableDataProvider(
            unitOfWork.Object,
            repository.Object,
            Mock.Of<IMapper>(),
            encryption.Object,
            Mock.Of<IVariableScopeDataProvider>(),
            Mock.Of<IResourceScopeFilter>());

        return (provider, encryption, inserted);
    }
}
