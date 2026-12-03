using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Squid.Core.Settings.PublishedSecrets;

namespace Squid.UnitTests.Settings.PublishedSecrets;

public sealed class KnownPublishedSecretsTests
{
    private static readonly Regex SecretLikeName = new("(key|secret|password|token)$", RegexOptions.IgnoreCase);

    // Committed values that look like secrets and are handled elsewhere or are not secrets: the Halibut certificate and its password are
    // validated by SelfCertValidator (thumbprint registry); the connection strings are the local-development database and Redis.
    private static readonly HashSet<string> HandledElsewhere = new(StringComparer.OrdinalIgnoreCase)
    {
        "SelfCert:Base64", "SelfCert:Password", "SquidStore:ConnectionString", "RedisCacheConnectionString"
    };

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData(KnownPublishedSecrets.PublishedJwtSymmetricKey, true)]
    [InlineData(KnownPublishedSecrets.PublishedJwtSymmetricKey + " ", false)]
    [InlineData("short", false)]
    [InlineData("an-operators-own-long-random-secret-value", false)]
    public void Jwt_NeedsReplacement_OnlyWhenMissingOrPublished(string configured, bool expected)
    {
        Jwt().NeedsReplacement(configured).ShouldBe(expected);
    }

    [Fact]
    public void EveryCommittedJwtKey_IsRegisteredAsPublished()
    {
        // Rotating the committed default without registering the old value would make installs still carrying it look private.
        foreach (var file in CommittedAppSettings())
        {
            var value = new ConfigurationBuilder().AddJsonFile(file).Build()[KnownPublishedSecrets.JwtSymmetricKeyPath];

            if (!string.IsNullOrWhiteSpace(value)) Jwt().NeedsReplacement(value).ShouldBeTrue($"{file} commits a JWT key that is not registered as published");
        }
    }

    [Fact]
    public void NoOtherCommittedSecretLikeValue_IsAcceptedSilently()
    {
        var registered = KnownPublishedSecrets.All.Select(s => s.SettingPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var file in CommittedAppSettings())
        foreach (var pair in new ConfigurationBuilder().AddJsonFile(file).Build().AsEnumerable().Where(p => !string.IsNullOrWhiteSpace(p.Value)))
        {
            if (!SecretLikeName.IsMatch(pair.Key) || pair.Key.Contains("_comment")) continue;
            if (registered.Contains(pair.Key) || HandledElsewhere.Contains(pair.Key)) continue;

            throw new ShouldAssertException($"{file} commits a value for {pair.Key}; register it in KnownPublishedSecrets (or, if it is handled elsewhere, in this test's list)");
        }
    }

    [Fact]
    public void Program_ReplacesPublishedSecretsAfterMigration_AndLayersThemOverTheHostConfiguration()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Squid.Api", "Program.cs"));

        source.ShouldContain("PublishedSecretReplacer.Resolve(configuration, connectionString, IsDevelopmentEnvironment())");
        source.ShouldContain("AddConfiguration(configuration).AddInMemoryCollection(secrets)");
        source.ShouldContain("c.AddDataDirectoryFile().AddInMemoryCollection(secrets ?? new Dictionary<string, string>())", customMessage: "the host builds its own configuration, so the replacement must be layered onto it too");
        source.IndexOf("PublishedSecretReplacer.Resolve", StringComparison.Ordinal).ShouldBeGreaterThan(source.IndexOf(".Run();", StringComparison.Ordinal), "the replacement lives in the database, so it runs after the schema is migrated");
        source.IndexOf("PublishedSecretReplacer.Resolve", StringComparison.Ordinal).ShouldBeLessThan(source.IndexOf("CreateHostBuilder(args, configuration, secrets)", StringComparison.Ordinal));
    }

    private static PublishedSecret Jwt() => KnownPublishedSecrets.All.Single(s => s.SettingPath == KnownPublishedSecrets.JwtSymmetricKeyPath);

    private static IEnumerable<string> CommittedAppSettings() => new[] { "src/Squid.Api/appsettings.json", "src/Squid.Api/appsettings.Development.json", "docker/squid/appsettings.json" }.Select(p => Path.Combine(RepositoryRoot(), p));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Squid.sln"))) directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Squid.sln not found above the test output directory");
    }
}
