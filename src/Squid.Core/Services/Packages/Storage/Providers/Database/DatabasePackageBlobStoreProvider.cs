using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Core.Settings.System;
using Squid.Message.Enums.PackageStorage;
using Squid.Message.Models.PackageStorage;

namespace Squid.Core.Services.Packages.Storage.Providers.Database;

public sealed class DatabasePackageBlobStoreProvider(SquidConnectionString connectionString) : IPackageBlobStoreProvider, IPackageBlobStoreLocation, ISingletonDependency
{
    /// <summary>The key of the one setting. Saved stores refer to it: never rename it.</summary>
    public const string NamespaceKey = "Namespace";

    /// <summary>The longest namespace; the same as the width of the column.</summary>
    public const int MaxNamespaceLength = 100;

    public string Kind => DatabasePackageBlobStore.StoreKind;

    public PackageStoreProviderDescriptor Describe()
    {
        return new PackageStoreProviderDescriptor
        {
            Kind = Kind,
            DisplayName = "Squid database",
            Description = "Keeps packages in the Squid database, so they survive a release and are shared by every replica with no volume to mount. Packages count toward the database size and its backups.",
            Fields =
            [
                new PackageStoreFieldDescriptor
                {
                    Key = NamespaceKey,
                    Label = "Namespace",
                    Kind = PackageStoreFieldKind.Text,
                    Required = false,
                    IsLocation = true,
                    Placeholder = "Leave empty unless this is a second database store",
                    HelpText = "Keeps the packages of this store apart from those of another database store in the same database. It cannot be changed while the store holds packages."
                }
            ]
        };
    }

    public IReadOnlyList<string> ValidateConfiguration(PackageBlobStoreConfiguration configuration)
    {
        var value = configuration.Property(NamespaceKey) ?? string.Empty;

        if (value.Length > MaxNamespaceLength)
            return [$"\"Namespace\" is longer than {MaxNamespaceLength} characters"];

        return value.Any(char.IsControl) ? ["\"Namespace\" contains a control character"] : [];
    }

    public IPackageBlobStore Create(PackageBlobStoreConfiguration configuration)
    {
        var problems = ValidateConfiguration(configuration);

        if (problems.Count > 0)
            throw new PackageStoreConfigurationInvalidException(Kind, problems);

        if (string.IsNullOrWhiteSpace(connectionString.Value))
            throw new PackageStoreConfigurationInvalidException(Kind, ["no database is configured to keep packages in"]);

        return new DatabasePackageBlobStore(connectionString.Value, NamespaceOf(configuration));
    }

    public async Task<PackageBlobStoreTestResult> TestAsync(PackageBlobStoreConfiguration configuration, CancellationToken ct)
    {
        var problems = ValidateConfiguration(configuration);

        if (problems.Count > 0)
            return new PackageBlobStoreTestResult { Success = false, Message = string.Join(" ", problems) };

        // The first-run setup runs before there is a database to test against; the settings are valid, and the store is probed once it is in use.
        if (string.IsNullOrWhiteSpace(connectionString.Value))
            return new PackageBlobStoreTestResult { Success = true, Message = "Packages will be kept in the Squid database; there is nothing to check before it is installed." };

        var result = await PackageBlobStoreProbe.RunAsync(Create(configuration), ct).ConfigureAwait(false);

        if (result.Success) result.Message = "Wrote, read back and deleted a probe blob in the Squid database.";

        return result;
    }

    public string DescribeLocation(PackageBlobStoreConfiguration configuration)
    {
        var storeNamespace = NamespaceOf(configuration);

        return storeNamespace.Length == 0 ? "Squid database" : $"Squid database ({storeNamespace})";
    }

    private static string NamespaceOf(PackageBlobStoreConfiguration configuration) => configuration.Property(NamespaceKey) ?? string.Empty;
}
