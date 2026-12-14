using System.Linq;
using Autofac;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Core.Services.Packages.Storage.Providers.Database;
using Squid.Core.Services.Packages.Storage.Providers.FileSystem;
using Squid.Core.Settings.System;
using Squid.Message.Enums.PackageStorage;
using Squid.Message.Models.PackageStorage;

namespace Squid.UnitTests.Services.Packages.Storage;

public sealed class DatabaseProviderContractTests
{
    private static DatabasePackageBlobStoreProvider Provider(string connectionString = "Host=127.0.0.1;Database=unit_never_connected")
    {
        var values = connectionString == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["SquidStore:ConnectionString"] = connectionString };

        return new DatabasePackageBlobStoreProvider(new SquidConnectionString(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    private static PackageBlobStoreConfiguration Config(string storeNamespace = null)
    {
        return new PackageBlobStoreConfiguration { Properties = storeNamespace == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Namespace"] = storeNamespace } };
    }

    /// <summary>Saved store records refer to these strings; changing one silently orphans every saved store. Rename only together with a data migration.</summary>
    [Fact]
    public void KindAndFieldKeys_ArePinned()
    {
        var descriptor = Provider().Describe();

        DatabasePackageBlobStore.StoreKind.ShouldBe("Database");
        DatabasePackageBlobStoreProvider.NamespaceKey.ShouldBe("Namespace");
        descriptor.Kind.ShouldBe("Database");
        descriptor.Fields.Select(f => f.Key).ShouldBe(["Namespace"]);
        descriptor.Fields.Single().Kind.ShouldBe(PackageStoreFieldKind.Text);
        descriptor.Fields.Single().Required.ShouldBeFalse();
        descriptor.Fields.Single().IsLocation.ShouldBeTrue("moving a store's namespace would orphan its blobs");
        descriptor.DisplayName.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Settings_AreValidatedByTheSharedRules_AndByTheProvider()
    {
        var provider = Provider();

        PackageStoreSettings.Validate(provider.Describe(), new Dictionary<string, string> { ["Namespace"] = "ok" }, new Dictionary<string, string>(), StoredSecrets.None).ShouldBeEmpty();
        PackageStoreSettings.Validate(provider.Describe(), new Dictionary<string, string> { ["Bucket"] = "x" }, new Dictionary<string, string>(), StoredSecrets.None).ShouldNotBeEmpty();

        provider.ValidateConfiguration(Config()).ShouldBeEmpty();
        provider.ValidateConfiguration(Config(new string('n', DatabasePackageBlobStoreProvider.MaxNamespaceLength))).ShouldBeEmpty();
        provider.ValidateConfiguration(Config(new string('n', DatabasePackageBlobStoreProvider.MaxNamespaceLength + 1))).ShouldNotBeEmpty();
        provider.ValidateConfiguration(Config("a\nb")).ShouldNotBeEmpty();
    }

    [Fact]
    public void Create_BuildsADatabaseStore_WithTheNamespace()
    {
        var store = (DatabasePackageBlobStore)Provider().Create(Config("tenant-a"));

        store.Kind.ShouldBe("Database");
        store.StoreNamespace.ShouldBe("tenant-a");
        ((DatabasePackageBlobStore)Provider().Create(Config())).StoreNamespace.ShouldBe(string.Empty);
    }

    [Fact]
    public void Create_RefusesInvalidSettings_AndAMissingDatabase()
    {
        Should.Throw<PackageStoreConfigurationInvalidException>(() => Provider().Create(Config(new string('n', 101))));
        Should.Throw<PackageStoreConfigurationInvalidException>(() => Provider(connectionString: null).Create(Config()));
    }

    [Fact]
    public async Task Test_WithNoDatabaseYet_PassesWithoutTouchingAnything_AsInTheFirstRunSetup()
    {
        var result = await Provider(connectionString: null).TestAsync(Config(), CancellationToken.None);

        result.Success.ShouldBeTrue(result.Message);
    }

    [Fact]
    public async Task Test_WithInvalidSettings_ReportsFailureInsteadOfThrowing()
    {
        var result = await Provider().TestAsync(Config("a\nb"), CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.Message.ShouldContain("Namespace");
    }

    [Fact]
    public async Task Test_WhenTheDatabaseCannotBeReached_ReportsFailureInsteadOfThrowing()
    {
        var result = await Provider("Host=127.0.0.1;Port=1;Database=unit_never_connected;Timeout=2;Command Timeout=2").TestAsync(Config(), CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.Message.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void DescribeLocation_NamesTheDatabase_AndTheNamespace()
    {
        Provider().DescribeLocation(Config()).ShouldBe("Squid database");
        Provider().DescribeLocation(Config("tenant-a")).ShouldBe("Squid database (tenant-a)");
    }

    [Fact]
    public void TheSetupCatalog_ListsBothProviders()
    {
        var kinds = PackageStoreProviderCatalog.Create(new ConfigurationBuilder().Build()).Select(p => p.Kind).ToList();

        kinds.ShouldBe([FileSystemPackageBlobStore.StoreKind, DatabasePackageBlobStore.StoreKind], ignoreOrder: true);
    }

    [Fact]
    public async Task TheStoreRegistry_BuildsADatabaseStore_ForASavedDatabaseRecord()
    {
        var table = new Support.FakePackageStoreDataProvider();
        var builder = new ContainerBuilder();

        builder.RegisterInstance<IPackageStoreDataProvider>(table);

        using var container = builder.Build();

        var registry = new PackageBlobStoreRegistry(container, [Provider()]);
        var saved = table.Seed("Db", DatabasePackageBlobStore.StoreKind, "{\"Namespace\":\"ns\"}");

        var store = await registry.ResolveAsync(saved.Id, CancellationToken.None);

        store.ShouldBeOfType<DatabasePackageBlobStore>().StoreNamespace.ShouldBe("ns");
    }
}
