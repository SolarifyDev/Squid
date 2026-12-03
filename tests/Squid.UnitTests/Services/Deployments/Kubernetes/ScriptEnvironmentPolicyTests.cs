using System;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Settings;
using Squid.Core.Settings.Scripts;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

public class ScriptEnvironmentPolicyTests
{
    private static readonly ScriptEnvironmentPolicy Default = new();

    // The non-breaking pin: anything that is not one of Squid's own secrets still reaches the script, including what an operator set for their scripts.
    [Theory]
    [InlineData("PATH")]
    [InlineData("HOME")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("AWS_REGION")]
    [InlineData("AWS_SECRET_ACCESS_KEY")]
    [InlineData("AZURE_CLIENT_SECRET")]
    [InlineData("DOCKER_PASSWORD")]
    [InlineData("MY_TOOL_TOKEN")]
    [InlineData("DB_PASSWORD")]
    [InlineData("GITHUB_PRIVATE_KEY")]
    [InlineData("REDIS_URL")]
    [InlineData("SECURITY_TOKEN")]
    [InlineData("AUTHENTICATION_MODE")]
    [InlineData("SQUID_CALAMARI_SCRIPT_TIMEOUT_MINUTES")]
    [InlineData("SQUID_API_KEY")]
    [InlineData("SQUID_ANYTHING_ELSE")]
    [InlineData("ASPNETCORE_ENVIRONMENT")]
    [InlineData("Kubernetes__HttpProxy")]
    [InlineData("ServerUrl__ExternalUrl")]
    [InlineData("Halibut__Polling__Port")]
    [InlineData("SecurityGroup")]
    [InlineData("SelfCertified")]
    public void Inheritable_ByDefault(string name) => Default.IsInheritable(name).ShouldBeTrue();

    [Theory]
    [InlineData("ConnectionStrings__Default")]
    [InlineData("ConnectionStrings:Default")]
    [InlineData("connectionstrings__default")]
    [InlineData("SquidStore__ConnectionString")]
    [InlineData("Security__VariableEncryption__MasterKey")]
    [InlineData("Security__Other__Setting")]
    [InlineData("SelfCert__Base64")]
    [InlineData("SelfCert__Password")]
    [InlineData("Authentication__Jwt__SymmetricKey")]
    [InlineData("Authentication__Wiltechs__SymmetricKey")]
    [InlineData("RedisCacheConnectionString")]
    [InlineData("Redis__Password")]
    [InlineData("EmbeddedServices__Postgres__Password")]
    [InlineData("EmbeddedServices__Redis__Password")]
    [InlineData("Bootstrap__Admin__Password")]
    [InlineData("Setup__Admin__PasswordHash")]
    [InlineData("Serilog__Seq__ApiKey")]
    [InlineData("SQUID_DB")]
    [InlineData("SQUID_REDIS")]
    [InlineData("SQUID_ADMIN_USER")]
    [InlineData("SQUID_ADMIN_PASSWORD")]
    [InlineData("")]
    public void NotInheritable_ByDefault(string name) => Default.IsInheritable(name).ShouldBeFalse();

    [Fact]
    public void Denylist_IsNotConfigurable_ByTheOperatorSetting()
    {
        // The operator setting only adds; nothing in it can lift a Squid secret off the deny list.
        var policy = new ScriptEnvironmentPolicy(new ScriptEnvironmentSetting { AdditionalDeniedNames = Array.Empty<string>(), AdditionalDeniedPrefixes = Array.Empty<string>() });

        policy.IsInheritable("Security__VariableEncryption__MasterKey").ShouldBeFalse();
    }

    [Fact]
    public void OperatorDenyList_HidesMore_ByNameAndByPrefix_AndIgnoresBlanks()
    {
        var policy = new ScriptEnvironmentPolicy(new ScriptEnvironmentSetting { AdditionalDeniedNames = new[] { "MY_TOOL_TOKEN", " ", null }, AdditionalDeniedPrefixes = new[] { "MYORG_", "" } });

        policy.IsInheritable("MY_TOOL_TOKEN").ShouldBeFalse();
        policy.IsInheritable("my_tool_token").ShouldBeFalse();
        policy.IsInheritable("MYORG_X").ShouldBeFalse();
        policy.IsInheritable("OTHER").ShouldBeTrue();
        policy.IsInheritable("PATH").ShouldBeTrue();
    }

    [Fact]
    public void Build_KeepsEverythingButSecrets_AndAddsExplicitUnfiltered()
    {
        var inherited = new Dictionary<string, string> { ["PATH"] = "/bin", ["Security__X"] = "s", ["DOCKER_PASSWORD"] = "d" };
        var explicitVars = new Dictionary<string, string> { ["KUBECONFIG"] = "/kc", ["SQUID_DB"] = "x" };

        var env = Default.Build(inherited, explicitVars);

        env.OrderBy(e => e.Key).Select(e => $"{e.Key}={e.Value}").ShouldBe(new[] { "DOCKER_PASSWORD=d", "KUBECONFIG=/kc", "PATH=/bin", "SQUID_DB=x" });
    }

    [Fact]
    public void Build_ExplicitOverridesInherited_AndNullExplicitIsFine()
    {
        Default.Build(new Dictionary<string, string> { ["PATH"] = "/a" }, new Dictionary<string, string> { ["PATH"] = "/b" })["PATH"].ShouldBe("/b");
        Default.Build(new Dictionary<string, string> { ["PATH"] = "/a" }, null)["PATH"].ShouldBe("/a");
    }

    [Fact]
    public void DroppedNames_ListsNamesOnly_Sorted()
    {
        var dropped = Default.DroppedNames(new Dictionary<string, string> { ["PATH"] = "/bin", ["ZED"] = "zzz-value", ["Security__K"] = "secret-value", ["SelfCert__A"] = "v" });

        dropped.ShouldBe(new List<string> { "Security__K", "SelfCert__A" });
        string.Join(' ', dropped).ShouldNotContain("secret-value");
    }

    [Fact]
    public void Setting_BindsAdditionsFromConfiguration_AndDefaultsToNone()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["ScriptEnvironment:AdditionalDeniedNames:0"] = "MY_TOOL_TOKEN",
            ["ScriptEnvironment:AdditionalDeniedPrefixes:0"] = "MYORG_"
        }).Build();

        var bound = new ScriptEnvironmentSetting(config);

        bound.AdditionalDeniedNames.ShouldBe(new[] { "MY_TOOL_TOKEN" });
        bound.AdditionalDeniedPrefixes.ShouldBe(new[] { "MYORG_" });
        new ScriptEnvironmentSetting(new ConfigurationBuilder().Build()).AdditionalDeniedNames.ShouldBeEmpty();
    }

    [Fact]
    public void SectionName_IsPinned() => ScriptEnvironmentSetting.SectionName.ShouldBe("ScriptEnvironment");

    // === The ledger: a setting that can carry a secret must be on the deny list ===

    // Settings that look as if they could hold a secret (a Password / Key / Secret / ConnectionString / Token / Hash member, or a bare string value) but do not.
    private static readonly HashSet<string> ReviewedNotSecret = new()
    {
        "DataDirectorySetting", "SerilogApplicationSetting", "SerilogServerUrlSetting", "ServerUrlSetting", "AllowableCorsOriginsSetting", "ApiKeySetting", "HalibutSetting"
    };

    private static readonly string[] SecretLooking = { "Password", "Key", "Secret", "ConnectionString", "Token", "Hash", "Base64" };

    private static IEnumerable<Type> SettingTypes() => typeof(IConfigurationSetting).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && typeof(IConfigurationSetting).IsAssignableFrom(t));

    private static bool CouldCarryASecret(Type type)
    {
        var bareString = type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IConfigurationSetting<>) && i.GetGenericArguments()[0] == typeof(string));
        var members = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string) || typeof(IConfigurationSetting).Assembly.GetType(p.PropertyType.FullName ?? "") != null);

        return bareString || members.Any(p => SecretLooking.Any(s => p.Name.Contains(s, StringComparison.OrdinalIgnoreCase)) || NestedCouldCarryASecret(p.PropertyType));
    }

    private static bool NestedCouldCarryASecret(Type type)
    {
        if (type.Namespace == null || !type.Namespace.StartsWith("Squid.Core.Settings", StringComparison.Ordinal)) return false;

        return type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(p => SecretLooking.Any(s => p.Name.Contains(s, StringComparison.OrdinalIgnoreCase)) && p.PropertyType == typeof(string));
    }

    [Fact]
    public void EverySettingThatCouldCarryASecret_IsOnTheDenyList_OrReviewedAsNotSecret()
    {
        var unclassified = SettingTypes().Where(CouldCarryASecret).Select(t => t.Name).Where(n => !ScriptEnvironmentDenylist.SecretSettings.ContainsKey(n) && !ReviewedNotSecret.Contains(n)).ToList();

        unclassified.ShouldBeEmpty("a setting that may hold a secret was added without deciding whether scripts may inherit it: add its configuration key to ScriptEnvironmentDenylist.SecretSettings (or, if it holds no secret, to ReviewedNotSecret here)");
    }

    [Fact]
    public void EveryLedgerEntry_NamesARealSettingClass_AndItsKeyIsDeniedInBothSpellings()
    {
        var names = SettingTypes().Select(t => t.Name).ToHashSet();

        foreach (var (setting, key) in ScriptEnvironmentDenylist.SecretSettings)
        {
            names.ShouldContain(setting, $"{setting} no longer exists");
            ScriptEnvironmentDenylist.IsDenied(key.Replace(":", "__") + "__Child").ShouldBeTrue($"{key} (env spelling)");
            ScriptEnvironmentDenylist.IsDenied(key).ShouldBeTrue($"{key} (colon spelling)");
        }
    }

    [Fact]
    public void EverySecretKeyTheSettingsReadFromConfiguration_IsDenied()
    {
        // The literal keys the settings classes read; changing one of them without the deny list moving fails here.
        foreach (var key in new[] { "SquidStore:ConnectionString", "Security:VariableEncryption:MasterKey", "SelfCert:Base64", "SelfCert:Password", "Authentication:Jwt:SymmetricKey", "Authentication:Wiltechs:SymmetricKey", "RedisCacheConnectionString", "Serilog:Seq:ApiKey", "Bootstrap:Admin:Password", "Setup:Admin:PasswordHash", "EmbeddedServices:Postgres:Password", "EmbeddedServices:Redis:Password" })
            ScriptEnvironmentDenylist.IsDenied(key.Replace(":", "__")).ShouldBeTrue(key);
    }
}
