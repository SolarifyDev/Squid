using System.Linq;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Squid.Message.Models.Deployments.Process;
using Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

namespace Squid.UnitTests.Services.Security;

/// <summary>
/// The secret step properties: which keys (the catalog's, nothing else), how they are stored (encrypted; a mask sent back keeps the stored value),
/// read (masked; a secret map keeps its names) and run (decrypted), and what a plan may write into one without carrying a secret. A real
/// AES-GCM encryption service is used, so "encrypted" means an envelope only the server's key opens.
/// </summary>
public class SecretActionPropertiesTests
{
    private const string Pool = IISDeployProperties.ApplicationPoolPassword;
    private const string AppPool = IISDeployProperties.WebApplicationApplicationPoolPassword;
    private const string PfxPassword = IISDeployProperties.CertificatePfxPassword;
    private const string SiteName = IISDeployProperties.WebSiteName;
    private const string SecretValues = KubernetesProperties.SecretValues;
    private const string Mask = SecretActionProperties.MaskedValue;

    private readonly VariableEncryptionService _encryption = RealEncryption();
    private readonly AtRestSecretProtector _protector;

    private Lazy<IAtRestSecretProtector> Lazily => new(() => _protector);

    public SecretActionPropertiesTests()
    {
        _protector = new AtRestSecretProtector(_encryption);
    }

    // ── Keys ────────────────────────────────────────────────────────────────

    [Fact]
    public void TheSecretKeys_AreExactlyTheCatalogs()
    {
        var catalog = ActionTypeCatalog.Specs.SelectMany(s => s.SecretKeys()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        SecretActionProperties.Keys.ShouldBe(catalog, ignoreOrder: true);
        catalog.ShouldContain(Pool);
        catalog.ShouldContain(SecretValues);
    }

    // Secrecy is the key's, whatever type a step names: two specs that declare one key must agree on it, and on its type.
    [Fact]
    public void NoTwoSpecs_DisagreeOnASecretKey()
    {
        var declared = ActionTypeCatalog.Specs.SelectMany(s => s.Properties ?? []).Where(p => SecretActionProperties.IsSecret(p.Key)).ToList();

        declared.Where(p => !p.Secret).Select(p => p.Key).ShouldBeEmpty("a key one spec marks Secret is secret in every spec that declares it");
        declared.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(p => p.Type).Distinct().Count() > 1).Select(g => g.Key).ShouldBeEmpty();
    }

    // An alias is read when the key is unset; a secret's alias would be stored, answered and logged in clear, so a secret key has none.
    [Fact]
    public void NoSecretKey_HasAnAlias()
    {
        ActionTypeCatalog.Specs.SelectMany(s => s.Properties ?? []).Where(p => p.Secret && p.Aliases is { Count: > 0 }).Select(p => p.Key).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Pool, true)]
    [InlineData("squid.action.iiswebsite.applicationpoolpassword", true)]
    [InlineData(SiteName, false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSecret_ByTheCatalogsKey_IgnoringCase(string key, bool expected) => SecretActionProperties.IsSecret(key).ShouldBe(expected);

    // ── Protect ─────────────────────────────────────────────────────────────

    [Fact]
    public void Protect_EncryptsEachSecret_AndLeavesPlainPropertiesAsTheyCame()
    {
        var stored = SecretActionProperties.Protect([Property(Pool, "pool-pw"), Property(SiteName, "Orders")], [], Lazily);

        stored.Single(p => p.PropertyName == SiteName).PropertyValue.ShouldBe("Orders");
        stored.Single(p => p.PropertyName == Pool).PropertyValue.ShouldStartWith("SQUID_ENCRYPTED");
        _protector.Unprotect(stored.Single(p => p.PropertyName == Pool).PropertyValue, SecretActionProperties.KdfScope).ShouldBe("pool-pw");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Protect_TheMaskSentBack_KeepsTheStoredValue_EncryptedOrPlainFromBefore(bool storedEncrypted)
    {
        var previous = storedEncrypted ? _protector.Protect("kept", SecretActionProperties.KdfScope) : "kept";

        var stored = SecretActionProperties.Protect([Property(Pool, Mask)], [Property(Pool, previous)], Lazily);

        Plain(stored, Pool).ShouldBe("kept");
        stored.Single().PropertyValue.ShouldStartWith("SQUID_ENCRYPTED", customMessage: "a plain value from before is encrypted the first time it is saved again");
    }

    [Fact]
    public void Protect_ANewValue_ReplacesTheStoredOne()
    {
        var stored = SecretActionProperties.Protect([Property(Pool, "new")], [Property(Pool, _protector.Protect("old", 0))], Lazily);

        Plain(stored, Pool).ShouldBe("new");
    }

    [Fact]
    public void Protect_TheMaskWithNothingStored_IsLeftOut_NeverStoredAsAValue()
    {
        SecretActionProperties.Protect([Property(Pool, Mask), Property(SiteName, "Orders")], [], Lazily).Select(p => p.PropertyName).ShouldBe([SiteName]);
    }

    // The UI moves the pool password between the web site and web application keys when the deployment type changes; the mask follows it.
    [Fact]
    public void Protect_TheMaskUnderANewKey_TakesTheOnlyStoredSecretOfTheSameName_TheWriteNoLongerSends()
    {
        var stored = SecretActionProperties.Protect([Property(AppPool, Mask)], [Property(Pool, _protector.Protect("moved", 0)), Property(PfxPassword, _protector.Protect("pfx", 0))], Lazily);

        Plain(stored, AppPool).ShouldBe("moved");
    }

    [Fact]
    public void Protect_TheMaskUnderANewKey_TakesNothing_WhenTheSameNamedSecretIsStillSent()
    {
        var stored = SecretActionProperties.Protect([Property(AppPool, Mask), Property(Pool, Mask)], [Property(Pool, _protector.Protect("site", 0))], Lazily);

        stored.Select(p => p.PropertyName).ShouldBe([Pool]);
        Plain(stored, Pool).ShouldBe("site");
    }

    [Fact]
    public void Protect_AMaskedMap_KeepsEachStoredValueByName_InTheShapeSent_AndANewNameIsEmpty()
    {
        var previous = _protector.Protect("{\"API_TOKEN\":\"t-1\",\"DB\":\"d-1\"}", 0);
        var sent = $"[{{\"Key\":\"API_TOKEN\",\"Value\":\"{Mask}\"}},{{\"Key\":\"DB\",\"Value\":\"d-2\"}},{{\"Key\":\"RENAMED\",\"Value\":\"{Mask}\"}}]";

        var stored = SecretActionProperties.Protect([Property(SecretValues, sent)], [Property(SecretValues, previous)], Lazily);

        Plain(stored, SecretValues).ShouldBe("[{\"Key\":\"API_TOKEN\",\"Value\":\"t-1\"},{\"Key\":\"DB\",\"Value\":\"d-2\"},{\"Key\":\"RENAMED\",\"Value\":\"\"}]");
    }

    [Fact]
    public void Protect_AMapWithoutMasks_IsStoredAsSent()
    {
        const string sent = "{\"API_TOKEN\":\"#{ApiToken}\", \"plus\":\"a+b<c>\"}";

        Plain(SecretActionProperties.Protect([Property(SecretValues, sent)], [], Lazily), SecretValues).ShouldBe(sent);
    }

    // A server without a master key cannot build the protector: a step that holds no secret is still written and read.
    [Fact]
    public void NoSecretThere_NeverBuildsTheProtector()
    {
        var unbuildable = Unbuildable();
        var dtos = new List<DeploymentActionPropertyDto> { Dto(SiteName, "Orders") };

        SecretActionProperties.Protect([Property(SiteName, "Orders")], [Property(SiteName, "Old")], unbuildable).ShouldHaveSingleItem();
        SecretActionProperties.Mask(dtos, unbuildable);
        SecretActionProperties.Unprotect(dtos, unbuildable);

        unbuildable.IsValueCreated.ShouldBeFalse();
    }

    [Fact]
    public void Protect_AValueThatLooksEncrypted_IsRefused_NeverStoredAsIfTheServerHadEncryptedIt()
    {
        var planted = _protector.Protect("someone else's secret", 0);

        var refused = Should.Throw<FluentValidation.ValidationException>(() => SecretActionProperties.Protect([Property(Pool, planted)], [], Lazily));

        refused.Errors.ShouldHaveSingleItem().ErrorMessage.ShouldNotContain(planted);
        Should.Throw<FluentValidation.ValidationException>(() => SecretActionProperties.Protect([Property(Pool, "SQUID_ENCRYPTED:legacy")], [], Lazily));
    }

    // A server whose master key is missing still saves what it saved before: nothing there to encrypt needs the protector.
    [Theory]
    [InlineData("")]
    [InlineData("#{IisPoolPassword}")]
    [InlineData(Mask)]
    public void Protect_EmptyAReferenceOrTheMask_NeverBuildsTheProtector(string value)
    {
        var unbuildable = Unbuildable();

        var stored = SecretActionProperties.Protect([Property(Pool, value)], [Property(Pool, "SQUID_ENCRYPTED_V2:stored")], unbuildable);

        stored.Single().PropertyValue.ShouldBe(value == Mask ? "SQUID_ENCRYPTED_V2:stored" : value);
        unbuildable.IsValueCreated.ShouldBeFalse();
    }

    [Fact]
    public void Protect_AMapOfReferences_IsStoredAsSent_WithoutTheProtector()
    {
        const string sent = "{\"API_TOKEN\":\"#{ApiToken}\",\"EMPTY\":\"\"}";
        var unbuildable = Unbuildable();

        SecretActionProperties.Protect([Property(SecretValues, sent)], [], unbuildable).Single().PropertyValue.ShouldBe(sent);
        unbuildable.IsValueCreated.ShouldBeFalse();
    }

    // ── Mask and Unprotect ──────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mask_HidesEachSecret_StoredEncryptedOrPlainFromBefore_AndKeepsTheRest(bool encrypted)
    {
        var properties = new List<DeploymentActionPropertyDto> { Dto(Pool, encrypted ? _protector.Protect("pw", 0) : "pw"), Dto(PfxPassword, ""), Dto(SiteName, "Orders") };

        SecretActionProperties.Mask(properties, Lazily);

        properties.Select(p => p.PropertyValue).ShouldBe([Mask, "", "Orders"]);
    }

    [Theory]
    [InlineData("{\"API_TOKEN\":\"t-1\",\"EMPTY\":\"\"}", "{\"API_TOKEN\":\"********\",\"EMPTY\":\"\"}")]
    [InlineData("[{\"Key\":\"API_TOKEN\",\"Value\":\"t-1\"}]", "[{\"Key\":\"API_TOKEN\",\"Value\":\"********\"}]")]
    [InlineData("[{\"key\":\"API_TOKEN\",\"value\":\"t-1\"}]", "[{\"key\":\"API_TOKEN\",\"value\":\"********\"}]")]
    [InlineData("{\"nested\":{\"a\":\"t-1\"}}", Mask)]
    [InlineData("not json", Mask)]
    public void Mask_ASecretMap_KeepsItsNamesAndMasksItsValues_AnythingElseWhole(string value, string expected)
    {
        var properties = new List<DeploymentActionPropertyDto> { Dto(SecretValues, _protector.Protect(value, 0)) };

        SecretActionProperties.Mask(properties, Lazily);

        properties.Single().PropertyValue.ShouldBe(expected);
    }

    [Fact]
    public void Mask_ALoneReference_IsShown_InAMapToo()
    {
        var properties = new List<DeploymentActionPropertyDto> { Dto(Pool, "#{IisPoolPassword}"), Dto(SecretValues, _protector.Protect("{\"A\":\"#{A}\",\"B\":\"b-1\"}", 0)) };

        SecretActionProperties.Mask(properties, Lazily);

        properties.Select(p => p.PropertyValue).ShouldBe(["#{IisPoolPassword}", "{\"A\":\"#{A}\",\"B\":\"********\"}"]);
    }

    // Only an encrypted map is decrypted (to find its names); a string secret is masked from its envelope alone.
    [Fact]
    public void Mask_AnEncryptedStringSecret_NeverBuildsTheProtector()
    {
        var unbuildable = Unbuildable();
        var properties = new List<DeploymentActionPropertyDto> { Dto(Pool, _protector.Protect("pw", 0)) };

        SecretActionProperties.Mask(properties, unbuildable);

        properties.Single().PropertyValue.ShouldBe(Mask);
        unbuildable.IsValueCreated.ShouldBeFalse();
    }

    [Fact]
    public void Mask_AMapThatDoesNotDecrypt_ReadsAsTheMask_InsteadOfFailingTheRead()
    {
        var otherKey = new AtRestSecretProtector(RealEncryption(seed: 9));
        var properties = new List<DeploymentActionPropertyDto> { Dto(SecretValues, otherKey.Protect("{\"A\":\"a-1\"}", 0)), Dto(SiteName, "Orders") };

        SecretActionProperties.Mask(properties, Lazily);
        SecretActionProperties.Mask([Dto(SecretValues, otherKey.Protect("{\"A\":\"a-1\"}", 0))], Unbuildable());

        properties.Select(p => p.PropertyValue).ShouldBe([Mask, "Orders"]);
    }

    [Fact]
    public void Unprotect_APlainValue_NeverBuildsTheProtector()
    {
        var unbuildable = Unbuildable();
        var properties = new List<DeploymentActionPropertyDto> { Dto(Pool, "#{IisPoolPassword}"), Dto(PfxPassword, "legacy") };

        SecretActionProperties.Unprotect(properties, unbuildable);

        properties.Select(p => p.PropertyValue).ShouldBe(["#{IisPoolPassword}", "legacy"]);
        unbuildable.IsValueCreated.ShouldBeFalse();
    }

    [Fact]
    public void Unprotect_DecryptsEachSecret_AndPassesAPlainOneFromBefore()
    {
        var properties = new List<DeploymentActionPropertyDto> { Dto(Pool, _protector.Protect("pw", 0)), Dto(PfxPassword, "legacy"), Dto(SiteName, "Orders") };

        SecretActionProperties.Unprotect(properties, Lazily);

        properties.Select(p => p.PropertyValue).ShouldBe(["pw", "legacy", "Orders"]);
    }

    // ── Plans ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("", true)]
    [InlineData(Mask, true)]
    [InlineData("#{AppPoolPassword}", true)]
    [InlineData("#{Pool | ToUpper}", true)]
    [InlineData("{\"API_TOKEN\":\"#{ApiToken}\",\"DB\":\"********\"}", true)]
    [InlineData("[{\"Key\":\"A\",\"Value\":\"#{A}\"}]", true)]
    [InlineData("hunter2", false)]
    [InlineData("pre-#{Pool}", false)]
    [InlineData("{\"API_TOKEN\":\"t-1\"}", false)]
    public void HoldsNoSecret_OnlyForNothing_TheMask_LoneReferences_AndMapsOfThem(string value, bool expected) => SecretActionProperties.HoldsNoSecret(value).ShouldBe(expected);

    // ── Helpers ─────────────────────────────────────────────────────────────

    private string Plain(IEnumerable<DeploymentActionProperty> stored, string key) => _protector.Unprotect(stored.Single(p => p.PropertyName == key).PropertyValue, SecretActionProperties.KdfScope);

    private static DeploymentActionProperty Property(string key, string value) => new() { ActionId = 1, PropertyName = key, PropertyValue = value };

    private static DeploymentActionPropertyDto Dto(string key, string value) => new() { ActionId = 1, PropertyName = key, PropertyValue = value };

    private static Lazy<IAtRestSecretProtector> Unbuildable() => new(() => throw new InvalidOperationException("MasterKey is empty or missing."));

    private static VariableEncryptionService RealEncryption(int seed = 1)
    {
        var key = Enumerable.Range(seed, 32).Select(i => (byte)i).ToArray();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(key) }).Build();

        return new VariableEncryptionService(new SecuritySetting(config));
    }
}
