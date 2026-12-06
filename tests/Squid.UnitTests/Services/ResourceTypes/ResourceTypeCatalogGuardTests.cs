using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.DeploymentExecution.Packages.Sources;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Plans;
using Squid.Core.Services.ResourceTypes;
using Squid.Core.Services.ResourceTypes.Catalogs;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;
using Squid.Message.Models.ResourceTypes;

namespace Squid.UnitTests.Services.ResourceTypes;

/// <summary>
/// The catalogs are derived from the code that reads the resources, and these guards keep them so: every account type the converter reads has a
/// descriptor and every descriptor's fields are its credentials class's; every feed type is classified by the server as its group says and every
/// package source or strategy handles some catalog type; every message marked with a discriminator or a shaped object agrees with its catalog;
/// every example passes as an AI agent's own create.
/// </summary>
public class ResourceTypeCatalogGuardTests
{
    private static readonly IResourceTypeCatalog Accounts = ResourceTypeCatalogs.Find(ResourceTypeKinds.Accounts);

    private static readonly IResourceTypeCatalog Feeds = ResourceTypeCatalogs.Find(ResourceTypeKinds.Feeds);

    [Fact]
    public void TheKinds_AreAContract()
    {
        (ResourceTypeKinds.Accounts, ResourceTypeKinds.Feeds).ShouldBe(("accounts", "feeds"));
        ResourceTypeCatalogs.All.Select(c => c.Kind).ShouldBe(["accounts", "feeds"], ignoreOrder: true);
    }

    // ── Accounts ────────────────────────────────────────────────────────────

    [Fact]
    public void EveryAccountType_TheConverterReads_HasADescriptor_AndViceVersa()
    {
        foreach (var accountType in Enum.GetValues<AccountType>())
        {
            var credentials = DeploymentAccountCredentialsConverter.GetCredentialsType(accountType);
            var described = ResourceTypeCatalogs.FindType(Accounts, accountType.ToString());

            (described != null).ShouldBe(credentials != null, $"{accountType}: an account type the converter reads credentials for is in the catalog, and only those");
            AccountTypeCatalog.WithoutCredentials.Contains(accountType).ShouldBe(credentials == null, $"{accountType}");
        }

        Accounts.Types.Select(t => t.Value!.GetValue<int>()).ShouldBe(Accounts.Types.Select(t => (int)Enum.Parse<AccountType>(t.Type)));
    }

    [Fact]
    public void EveryAccountField_IsItsCredentialsClassesProperty_UnderTheNameItIsStoredWith_SecretAndRequiredAsMarked()
    {
        foreach (var type in Accounts.Types)
        {
            var credentials = DeploymentAccountCredentialsConverter.GetCredentialsType(Enum.Parse<AccountType>(type.Type))!;
            var stored = JsonNode.Parse(DeploymentAccountCredentialsConverter.Serialize(Filled(credentials)))!.AsObject().Select(p => p.Key).ToList();

            type.Fields.Select(f => f.Name).ShouldBe(stored, ignoreOrder: true, type.Type);

            foreach (var property in credentials.GetProperties())
            {
                var field = ResourceTypeCatalogs.FindField(type, AccountTypeCatalog.CredentialsLocation, property.Name)!;

                (field.Secret, field.Required).ShouldBe((property.IsDefined(typeof(SecretFieldAttribute)), property.IsDefined(typeof(RequiredFieldAttribute))), $"{type.Type}.{property.Name}");
                field.Help.ShouldNotBeNullOrWhiteSpace($"{type.Type}.{property.Name} needs a [FieldHelp]");
                field.Help.Length.ShouldBeLessThanOrEqualTo(FieldHelpAttribute.MaxLength);
                if (field.Secret) property.GetCustomAttribute<FieldHelpAttribute>()!.Example.ShouldBeNull($"{type.Type}.{property.Name}: a secret field's example is a marker, never a value");
            }

            type.Summary.ShouldNotBeNullOrWhiteSpace(type.Type);
        }
    }

    // Only real secrets are secret: what the gap analysis found missing (an AWS access key id, an Azure tenant id needing a slot).
    [Theory]
    [InlineData(AccountType.UsernamePassword, "username", false)]
    [InlineData(AccountType.UsernamePassword, "password", true)]
    [InlineData(AccountType.AmazonWebServicesAccount, "accessKey", false)]
    [InlineData(AccountType.AmazonWebServicesAccount, "secretKey", true)]
    [InlineData(AccountType.AmazonWebServicesRoleAccount, "roleArn", false)]
    [InlineData(AccountType.AzureServicePrincipal, "clientId", false)]
    [InlineData(AccountType.AzureServicePrincipal, "tenantId", false)]
    [InlineData(AccountType.AzureServicePrincipal, "subscriptionNumber", false)]
    [InlineData(AccountType.AzureServicePrincipal, "key", true)]
    [InlineData(AccountType.AzureOidc, "clientId", false)]
    [InlineData(AccountType.GoogleCloudAccount, "jsonKey", true)]
    [InlineData(AccountType.SshKeyPair, "username", false)]
    [InlineData(AccountType.SshKeyPair, "privateKeyFile", true)]
    [InlineData(AccountType.Token, "token", true)]
    [InlineData(AccountType.ClientCertificate, "clientCertificateKeyData", true)]
    [InlineData(AccountType.OpenClawGateway, "gatewayToken", true)]
    public void OnlyRealSecrets_AreSecret(AccountType accountType, string field, bool secret)
    {
        ResourceTypeCatalogs.FindField(ResourceTypeCatalogs.FindType(Accounts, accountType.ToString()), "credentials", field)!.Secret.ShouldBe(secret);
    }

    // A credential field without [SecretField] is plain to an agent's plan, and an account read echoes it. The two must agree field by field:
    // a field the read echoes is plain, and a field the read masks is secret. A new credential field breaks this until it is classified on purpose.
    [Fact]
    public void ThePlainCredentialFields_AreExactlyTheOnesAnAccountReadEchoes()
    {
        foreach (var type in Accounts.Types)
        {
            var accountType = Enum.Parse<AccountType>(type.Type);
            var credentials = DeploymentAccountCredentialsConverter.GetCredentialsType(accountType)!;
            var values = credentials.GetProperties().ToDictionary(p => p, p => $"v-{p.Name}-{Guid.NewGuid():N}");
            var instance = Activator.CreateInstance(credentials)!;

            foreach (var (property, value) in values) property.SetValue(instance, value);

            var summary = DeploymentAccountService.BuildCredentialsSummary(accountType, instance);
            var read = JsonSerializer.Serialize(summary, summary.GetType());
            var echoed = values.Where(v => read.Contains(v.Value)).Select(v => JsonNamingPolicy.CamelCase.ConvertName(v.Key.Name));

            type.Fields.Where(f => !f.Secret).Select(f => f.Name).ShouldBe(echoed, ignoreOrder: true, $"{type.Type}: the plain fields of the catalog are what the account read shows unmasked");
        }
    }

    // The whole classification, pinned: a field moving between plain and secret (or a new one) is a decision, made here on purpose.
    [Fact]
    public void EveryAccountTypesFieldClassification_IsPinned()
    {
        var pinned = new Dictionary<string, (string[] Plain, string[] Secret)>
        {
            ["UsernamePassword"] = (["username"], ["password"]),
            ["SshKeyPair"] = (["username"], ["privateKeyFile", "privateKeyPassphrase"]),
            ["Token"] = ([], ["token"]),
            ["AzureServicePrincipal"] = (["subscriptionNumber", "clientId", "tenantId"], ["key"]),
            ["AmazonWebServicesAccount"] = (["accessKey"], ["secretKey"]),
            ["AmazonWebServicesRoleAccount"] = (["accessKey", "roleArn", "sessionDuration"], ["secretKey", "externalId"]),
            ["ClientCertificate"] = ([], ["clientCertificateData", "clientCertificateKeyData"]),
            ["AzureOidc"] = (["subscriptionNumber", "clientId", "tenantId"], ["jwt"]),
            ["GoogleCloudAccount"] = ([], ["jsonKey"]),
            ["AmazonWebServicesOidcAccount"] = (["roleArn"], ["webIdentityToken"]),
            ["OpenClawGateway"] = ([], ["gatewayToken", "hooksToken"])
        };

        Accounts.Types.Select(t => t.Type).ShouldBe(pinned.Keys, ignoreOrder: true);

        foreach (var type in Accounts.Types)
        {
            type.Fields.Where(f => !f.Secret).Select(f => f.Name).ShouldBe(pinned[type.Type].Plain, ignoreOrder: true, type.Type);
            type.Fields.Where(f => f.Secret).Select(f => f.Name).ShouldBe(pinned[type.Type].Secret, ignoreOrder: true, type.Type);
        }
    }

    // One name, one secrecy: a field called the same in two types (username, accessKey, secretKey) is secret in both or in neither, so what an
    // agent learns about it once holds everywhere. The same within the feed types.
    [Theory]
    [InlineData(ResourceTypeKinds.Accounts)]
    [InlineData(ResourceTypeKinds.Feeds)]
    public void EveryFieldName_HasOneSecrecy_AcrossTheKindsTypes(string kind)
    {
        var mixed = ResourceTypeCatalogs.Find(kind).Types.SelectMany(t => t.Fields).GroupBy(f => (f.In, Name: f.Name.ToLowerInvariant())).Where(g => g.Select(f => f.Secret).Distinct().Count() > 1).Select(g => g.Key.Name).ToList();

        mixed.ShouldBeEmpty();
    }

    [Fact]
    public void EveryMessageWithAccountCredentials_IsShapedByTheAccountCatalog()
    {
        var messages = typeof(CreateDeploymentAccountCommand).Assembly.GetTypes().Where(t => t.GetProperty("AccountType")?.PropertyType == typeof(AccountType) && t.GetProperty("Credentials")?.PropertyType == typeof(JsonElement?)).ToList();

        messages.Count.ShouldBe(4);

        foreach (var message in messages)
        {
            ResourceTypeSubject.DiscriminatorOf(message)!.GetCustomAttribute<ResourceTypeDiscriminatorAttribute>()!.Kind.ShouldBe(ResourceTypeKinds.Accounts, message.Name);
            ResourceTypeSubject.IsShaped(message.GetProperty("Credentials")).ShouldBeTrue(message.Name);
        }
    }

    // ── Feeds ───────────────────────────────────────────────────────────────

    [Fact]
    public void EveryFeedType_IsClassifiedByTheServer_AsItsGroupSays_AndNoneIsReserved()
    {
        foreach (var name in Feeds.Types.SelectMany(t => (t.Aliases ?? []).Prepend(t.Type)))
        {
            var group = FeedTypeCatalog.GroupOf(name)!.Value;
            var container = group is FeedTypeCatalog.FeedGroup.ContainerRegistry or FeedTypeCatalog.FeedGroup.AwsContainerRegistry;

            if (!ReadAsBoth.Contains(name)) DockerRegistryAuthHelper.IsContainerRegistryFeed(new ExternalFeed { FeedType = name }).ShouldBe(container, name);
            PackageFeedKinds.Classify(name).ShouldBe(ExpectedKind(group), name);
            BuiltInFeed.IsReservedType(name).ShouldBeFalse(name);
        }
    }

    // The feed pages' spelling of a GitHub feed that the container-registry strategies also claim ("Container Registry" in it): an existing
    // server ambiguity the catalog does not resolve, listed so no other name may join it unnoticed.
    private static readonly string[] ReadAsBoth = ["GitHub Container Registry"];

    // Only the property keys some server code reads are plain fields; the rest are informational. Scanned in the sources: a key is read when
    // its accessor (ExternalFeedProperties.Get<Key>) is called outside its own file.
    [Fact]
    public void AFeedPropertyIsInformational_ExactlyWhenNoServerCodeReadsIt_AndClaimsNoDefault()
    {
        var sources = Directory.GetFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories).Where(f => !f.EndsWith("ExternalFeedProperties.cs", StringComparison.Ordinal)).Select(File.ReadAllText).ToList();

        foreach (var field in Feeds.Types.SelectMany(t => t.Fields).Where(f => f.In == FeedTypeCatalog.PropertiesLocation).DistinctBy(f => f.Name))
        {
            var read = sources.Any(text => text.Contains($"ExternalFeedProperties.Get{field.Name}(", StringComparison.Ordinal));

            field.Informational.ShouldBe(!read, field.Name);
            field.Default.ShouldBeNull(field.Name);
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Squid.sln"))) directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Squid.sln not found above the test binaries");
    }

    private static PackageFeedKind ExpectedKind(FeedTypeCatalog.FeedGroup group) => group switch
    {
        FeedTypeCatalog.FeedGroup.NuGet => PackageFeedKind.NuGet,
        FeedTypeCatalog.FeedGroup.Helm => PackageFeedKind.Helm,
        FeedTypeCatalog.FeedGroup.GitHub => PackageFeedKind.GitHub,
        _ => PackageFeedKind.Other
    };

    // The other way round: whatever reads feeds by type (a package source, a search, version or notes strategy) handles some catalog type, so a
    // feed kind the server learns to read cannot be left out of the catalog. Only the built-in feed, which is never created, is exempt.
    [Fact]
    public void EveryFeedTypeHandler_HandlesACatalogType()
    {
        var names = Feeds.Types.SelectMany(t => (t.Aliases ?? []).Prepend(t.Type)).ToList();
        var handlers = typeof(FeedTypeCatalog).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && t.GetMethod("CanHandle", [typeof(string)])?.ReturnType == typeof(bool)).ToList();

        handlers.Count.ShouldBeGreaterThanOrEqualTo(20);

        foreach (var handler in handlers)
        {
            var instance = RuntimeHelpers.GetUninitializedObject(handler);
            var canHandle = handler.GetMethod("CanHandle", [typeof(string)])!;

            if ((bool)canHandle.Invoke(instance, [BuiltInFeed.FeedType])!) continue;

            names.Any(n => (bool)canHandle.Invoke(instance, [n])!).ShouldBeTrue($"{handler.Name} handles no feed type of the catalog; add the type it reads to FeedTypeCatalog");
        }
    }

    [Fact]
    public void EveryFeedField_IsACreateCommandField_OrAStoredPropertyKey_SecretAsTheCommandMarksIt()
    {
        var keys = typeof(ExternalFeedProperties).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();

        foreach (var field in Feeds.Types.SelectMany(t => t.Fields))
        {
            if (field.In == FeedTypeCatalog.PropertiesLocation)
            {
                keys.ShouldContain(field.Name);
                field.Secret.ShouldBeFalse();
                continue;
            }

            field.In.ShouldBeNull();
            var property = typeof(CreateExternalFeedCommand).GetProperty(field.Name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)!;

            field.Secret.ShouldBe(property.IsDefined(typeof(SecretFieldAttribute)), field.Name);
        }
    }

    // ── Messages ────────────────────────────────────────────────────────────

    [Fact]
    public void EveryMarkedMessage_NamesAKnownCatalog_UnderItsDiscriminator_AndItsShapedObjectsAreItsLocations()
    {
        var messages = typeof(CreateDeploymentAccountCommand).Assembly.GetTypes().Where(t => ResourceTypeSubject.DiscriminatorOf(t) != null || ResourceTypeSubject.ShapedOf(t).Any()).ToList();

        messages.Count.ShouldBe(6);

        foreach (var message in messages)
        {
            var discriminator = ResourceTypeSubject.DiscriminatorOf(message).ShouldNotBeNull($"{message.Name} has a shaped object but names no type");
            var catalog = ResourceTypeCatalogs.Find(discriminator.GetCustomAttribute<ResourceTypeDiscriminatorAttribute>()!.Kind).ShouldNotBeNull(message.Name);
            var locations = catalog.Types.SelectMany(t => t.Fields).Select(f => f.In).Where(l => l != null).Distinct();

            ResourceTypeSubject.JsonName(discriminator).ShouldBe(catalog.Discriminator, message.Name);
            ResourceTypeSubject.ShapedOf(message).Select(ResourceTypeSubject.JsonName).ShouldBe(locations, ignoreOrder: true, message.Name);
        }

        ResourceTypeCatalogs.All.Select(c => c.Kind).ShouldAllBe(kind => messages.Any(m => ResourceTypeSubject.DiscriminatorOf(m)!.GetCustomAttribute<ResourceTypeDiscriminatorAttribute>()!.Kind == kind));
    }

    // ── Examples ────────────────────────────────────────────────────────────

    public static IEnumerable<object[]> Examples() => Accounts.Types.Select(t => new object[] { ResourceTypeKinds.Accounts, t.Type }).Concat(Feeds.Types.Select(t => new object[] { ResourceTypeKinds.Feeds, t.Type }));

    // Each example, with a name, is a create an AI agent may send as it is: no issue, no secret written out, every secret a marker in a secret field.
    [Theory]
    [MemberData(nameof(Examples))]
    public void EveryExample_PassesAsAnAgentsOwnCreate(string kind, string typeName)
    {
        var type = ResourceTypeCatalogs.FindType(ResourceTypeCatalogs.Find(kind), typeName)!;
        var messageType = kind == ResourceTypeKinds.Accounts ? typeof(CreateDeploymentAccountCommand) : typeof(CreateExternalFeedCommand);
        var body = (JsonObject)type.Example.DeepClone();
        body["name"] = "example";
        var operation = new PlanOperationDto { OperationId = "op", Body = JsonSerializer.SerializeToElement(body) };

        PlanSecrets.LiteralSecretFields(operation, messageType).ShouldBeEmpty(typeName);
        PlanSecrets.Find(operation).ShouldAllBe(site => PlanSecrets.IsSecretField(operation, site, messageType), typeName);

        var bound = JsonSerializer.Deserialize(PlanSecrets.WithPlaceholders(operation).Body!.Value.GetRawText(), messageType, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        ResourceTypeIssues.Of(ResourceTypeSubject.Of(bound)).ShouldBeEmpty(typeName);
    }

    private static object Filled(Type credentials)
    {
        var instance = Activator.CreateInstance(credentials)!;

        foreach (var property in credentials.GetProperties()) property.SetValue(instance, "x");

        return instance;
    }
}
