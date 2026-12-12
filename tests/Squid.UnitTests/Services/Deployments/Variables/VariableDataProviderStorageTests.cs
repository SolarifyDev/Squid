using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.Extensions.Configuration;
using MockQueryable;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Squid.Message.Enums;
using Squid.UnitTests.Services.Security;

namespace Squid.UnitTests.Services.Deployments.Variables;

public class VariableDataProviderStorageTests
{
    private const int SetId = 42;

    [Fact]
    public async Task AddVariables_PreEncryptedValidModernCiphertexts_ArePersistedVerbatimWithoutReEncrypting()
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
        encryption.Verify(e => e.Decrypt(It.IsAny<string>(), It.IsAny<EncryptionContext>()), Times.Never);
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

    [Theory]
    [InlineData("V2", "SQUID_ENCRYPTED_V2:")]
    [InlineData("V3", "SQUID_ENCRYPTED_V3:")]
    public async Task AddVariables_PreEncryptedV1Secret_UpgradesToActiveFormatWithoutDoubleEncrypting(string writeFormat, string expectedPrefix)
    {
        var masterKey = VariableEncryptionServiceB10Tests.GetTestMasterKey();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(masterKey),
                ["Security:VariableEncryption:WriteFormat"] = writeFormat
            })
            .Build();
        var realEncryption = new VariableEncryptionService(new SecuritySetting(config));
        var v1Ciphertext = VariableEncryptionServiceB10Tests.ConstructV1Envelope("v1-secret-value", SetId, masterKey);

        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository>();
        var inserted = new List<Variable>();
        repository.Setup(r => r.InsertAllAsync(It.IsAny<IEnumerable<Variable>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Variable>, CancellationToken>((vars, _) => inserted.AddRange(vars))
            .Returns(Task.CompletedTask);
        unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var provider = new VariableDataProvider(
            unitOfWork.Object,
            repository.Object,
            Mock.Of<IMapper>(),
            realEncryption,
            Mock.Of<IVariableScopeDataProvider>(),
            Mock.Of<IResourceScopeFilter>());

        var variables = new List<Variable>
        {
            new() { Name = "LegacyV1Secret", Type = VariableType.Password, IsSensitive = true, Value = v1Ciphertext }
        };

        await provider.AddVariablesAsync(SetId, variables, new HashSet<int> { 0 }, CancellationToken.None);

        var stored = inserted.Single().Value;
        stored.ShouldStartWith(expectedPrefix, customMessage: "untouched V1 secrets must upgrade to the active modern envelope on save.");
        realEncryption.Decrypt(stored, new EncryptionContext(EncryptionPurposes.Variable, SetId)).ShouldBe("v1-secret-value",
            customMessage: "V1 secret must be decrypted before re-encrypting (never double-encrypted).");
    }

    [Fact]
    public async Task AddVariables_AllVariablesModernPreEncrypted_TriggersZeroCryptoCallsOnSpy()
    {
        var (provider, encryption, inserted) = BuildProvider();
        var variables = new List<Variable>
        {
            new() { Name = "SecretV2", Type = VariableType.Password, IsSensitive = true, Value = "SQUID_ENCRYPTED_V2:a" },
            new() { Name = "SecretV3", Type = VariableType.Password, IsSensitive = true, Value = "SQUID_ENCRYPTED_V3:b" }
        };

        await provider.AddVariablesAsync(SetId, variables, new HashSet<int> { 0, 1 }, CancellationToken.None);

        inserted.Select(v => v.Value).ShouldBe(["SQUID_ENCRYPTED_V2:a", "SQUID_ENCRYPTED_V3:b"]);
        encryption.Verify(e => e.EncryptSensitiveVariablesAsync(It.IsAny<List<Variable>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        encryption.Verify(e => e.EncryptAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        encryption.Verify(e => e.Encrypt(It.IsAny<string>(), It.IsAny<EncryptionContext>()), Times.Never);
        encryption.Verify(e => e.Decrypt(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        encryption.Verify(e => e.Decrypt(It.IsAny<string>(), It.IsAny<EncryptionContext>()), Times.Never);
        encryption.Verify(e => e.DecryptSensitiveVariablesAsync(It.IsAny<List<Variable>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetVariablesByVariableSetIds_DecryptsAcrossSetsInSingleFlattenedBatch_PreservingRequestedOrder()
    {
        var repository = new Mock<IRepository>();
        var encryption = new Mock<IVariableEncryptionService>();
        var stored = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 20, Name = "B", SortOrder = 0, IsSensitive = true, Value = "SQUID_ENCRYPTED_V3:b" },
            new() { Id = 2, VariableSetId = 10, Name = "A", SortOrder = 0, IsSensitive = true, Value = "SQUID_ENCRYPTED_V3:a" }
        };

        repository.Setup(r => r.QueryNoTracking<Variable>(It.IsAny<Expression<Func<Variable, bool>>>()))
            .Returns((Expression<Func<Variable, bool>> predicate) =>
            {
                var filtered = predicate == null ? stored : stored.Where(predicate.Compile()).ToList();
                return filtered.AsQueryable().BuildMock();
            });

        List<Variable> receivedBatch = null;
        encryption.Setup(e => e.DecryptSensitiveVariablesAsync(It.IsAny<List<Variable>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((List<Variable> vars, CancellationToken _) =>
            {
                receivedBatch = vars;
                return vars.Select(v => new Variable { Id = v.Id, VariableSetId = v.VariableSetId, Name = v.Name, IsSensitive = v.IsSensitive, Value = $"plain({v.Name})" }).ToList();
            });

        var provider = new VariableDataProvider(
            Mock.Of<IUnitOfWork>(),
            repository.Object,
            Mock.Of<IMapper>(),
            encryption.Object,
            Mock.Of<IVariableScopeDataProvider>(),
            Mock.Of<IResourceScopeFilter>());

        var result = await provider.GetVariablesByVariableSetIdsAsync([10, 20], CancellationToken.None);

        result.Select(v => (v.VariableSetId, v.Value)).ShouldBe([(10, "plain(A)"), (20, "plain(B)")]);
        receivedBatch.Select(v => v.VariableSetId).ShouldBe([10, 20]);
        encryption.Verify(e => e.DecryptSensitiveVariablesAsync(It.IsAny<List<Variable>>(), It.IsAny<CancellationToken>()), Times.Once);
        encryption.Verify(e => e.DecryptSensitiveVariablesAsync(It.IsAny<List<Variable>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static (VariableDataProvider Provider, Mock<IVariableEncryptionService> Encryption, List<Variable> Inserted) BuildProvider()
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository>();
        var encryption = new Mock<IVariableEncryptionService>();
        var inserted = new List<Variable>();

        encryption.Setup(e => e.IsValidEncryptedValue(It.IsAny<string>()))
            .Returns<string>(v => !string.IsNullOrEmpty(v) && (v.StartsWith("SQUID_ENCRYPTED_V3:", StringComparison.Ordinal) || v.StartsWith("SQUID_ENCRYPTED_V2:", StringComparison.Ordinal) || v.StartsWith("SQUID_ENCRYPTED:", StringComparison.Ordinal)));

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
