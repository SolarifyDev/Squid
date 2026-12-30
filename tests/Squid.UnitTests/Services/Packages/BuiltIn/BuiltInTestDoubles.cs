using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.PackageStorage;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Core.Services.Packages.Versioning;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Message.Constants;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.PackageVersioning;
using Squid.UnitTests.Services.Packages.Storage.Support;
using Squid.UnitTests.Services.Packages.Versioning;

namespace Squid.UnitTests.Services.Packages.BuiltIn;

/// <summary>Builds the archives the tests push.</summary>
internal static class TestArchives
{
    public static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                // A fixed time: CreateEntry stamps "now" at 2 s granularity, so the same content would be different bytes across a boundary.
                var entry = zip.CreateEntry(name);

                entry.LastWriteTime = new DateTimeOffset(2024, 1, 2, 3, 4, 6, TimeSpan.Zero);

                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));

                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }

    public static byte[] TarGz(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();

        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var (name, content) in entries)
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        }

        return buffer.ToArray();
    }

    public static byte[] PlainTar(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();

        using (var tar = new TarWriter(buffer, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        }

        return buffer.ToArray();
    }

    public static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>The built-in package index in memory, with the same case-insensitive id and exact version matching as the real one.</summary>
internal sealed class FakeBuiltInPackageDataProvider : IBuiltInPackageDataProvider
{
    private readonly List<BuiltInPackage> _rows = new();
    private readonly Dictionary<(int, string), string> _canonical = new();
    private int _nextId = 1;

    public IReadOnlyList<BuiltInPackage> Rows => _rows;

    public int CanonicalCalls { get; private set; }

    public int Inserts { get; private set; }

    public int Replaces { get; private set; }

    /// <summary>Runs just before an insert, so a test can have another push win the version in between the check and the insert.</summary>
    public Action<BuiltInPackage> BeforeInsert { get; set; }

    /// <summary>Makes the replace fail the way the atomic release check does.</summary>
    public bool BlockReplace { get; set; }

    public BuiltInPackage Seed(int feedId, string packageId, string version, string sha256, DateTimeOffset? published = null, int storeId = 1, string fingerprint = null)
    {
        sha256 = sha256.PadRight(64, '0');

        var row = new BuiltInPackage { Id = _nextId++, FeedId = feedId, PackageId = packageId, Version = version, Sha256 = sha256, ContentFingerprint = fingerprint, FileExtension = ".zip", StoreId = storeId, BlobKey = BuiltInBlobKey.For(sha256, ".zip"), SizeBytes = 10, PublishedDate = published ?? DateTimeOffset.UtcNow, Source = "api" };

        _rows.Add(row);
        _canonical.TryAdd((feedId, packageId.ToLowerInvariant()), packageId);

        return row;
    }

    public Task<string> ResolveCanonicalIdAsync(int feedId, string packageId, CancellationToken ct)
    {
        CanonicalCalls++;

        _canonical.TryAdd((feedId, packageId.ToLowerInvariant()), packageId);

        return Task.FromResult(_canonical[(feedId, packageId.ToLowerInvariant())]);
    }

    public Task<BuiltInPackage> GetAsync(int feedId, string packageId, string version, CancellationToken ct)
    {
        return Task.FromResult(_rows.FirstOrDefault(r => r.FeedId == feedId && string.Equals(r.PackageId, packageId, StringComparison.OrdinalIgnoreCase) && r.Version == version));
    }

    public Task<List<BuiltInPackage>> ListVersionsAsync(int feedId, string packageId, CancellationToken ct)
    {
        return Task.FromResult(_rows.Where(r => r.FeedId == feedId && string.Equals(r.PackageId, packageId, StringComparison.OrdinalIgnoreCase)).OrderByDescending(r => r.PublishedDate).ToList());
    }

    public Task<List<BuiltInPackage>> ListNewestAsync(int feedId, string packageId, CancellationToken ct) => throw new NotSupportedException("asked of a real database in the integration tests");

    public Task<List<BuiltInPackageDto>> ListPackagesAsync(int feedId, string filter, int take, CancellationToken ct)
    {
        var matching = _rows.Where(r => r.FeedId == feedId && r.PackageId.Contains(filter ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        return Task.FromResult(matching.GroupBy(r => r.PackageId).Select(g => new BuiltInPackageDto { PackageId = g.Key, VersionCount = g.Count(), LastPublishedDate = g.Max(r => r.PublishedDate) }).OrderBy(p => p.PackageId).Take(take).ToList());
    }

    public int Learned { get; private set; }

    public Task LearnAsync(BuiltInPackage package, CancellationToken ct)
    {
        Learned++;

        var row = _rows.Single(r => r.Id == package.Id && r.Sha256 == package.Sha256);

        (row.Facts, row.PublicValues) = (package.Facts, package.PublicValues);

        return Task.CompletedTask;
    }

    public Task InsertAsync(BuiltInPackage package, CancellationToken ct)
    {
        Inserts++;

        BeforeInsert?.Invoke(package);

        if (_rows.Any(r => r.FeedId == package.FeedId && string.Equals(r.PackageId, package.PackageId, StringComparison.OrdinalIgnoreCase) && r.Version == package.Version))
            throw new PackageVersionAlreadyExistsException(package.PackageId, package.Version);

        package.Id = _nextId++;
        _rows.Add(package);

        return Task.CompletedTask;
    }

    public Task ReplaceContentAsync(int id, BuiltInPackage content, CancellationToken ct)
    {
        Replaces++;

        if (BlockReplace) throw new PackageVersionInUseException(content.PackageId, content.Version);

        var row = _rows.Single(r => r.Id == id);

        row.FileExtension = content.FileExtension;
        row.SizeBytes = content.SizeBytes;
        row.Sha256 = content.Sha256;
        row.ContentFingerprint = content.ContentFingerprint;
        row.StoreId = content.StoreId;
        row.BlobKey = content.BlobKey;
        row.Source = content.Source;
        row.Facts = content.Facts;
        row.DeleteAfterDeploy = content.DeleteAfterDeploy;
        row.BlobDeletedDate = null;

        return Task.CompletedTask;
    }

    public int Restores { get; private set; }

    public Task RestoreContentAsync(int id, BuiltInPackage content, CancellationToken ct)
    {
        Restores++;

        var row = _rows.Single(r => r.Id == id);

        if (row.BlobDeletedDate == null || row.ContentFingerprint != content.ContentFingerprint)
            throw new PackageVersionAlreadyExistsException(content.PackageId, content.Version);

        row.Sha256 = content.Sha256;
        row.StoreId = content.StoreId;
        row.BlobKey = content.BlobKey;
        row.DeleteAfterDeploy = content.DeleteAfterDeploy;
        row.BlobDeletedDate = null;

        return Task.CompletedTask;
    }

    public Task<bool> KeepAsync(int id, CancellationToken ct)
    {
        var row = _rows.Single(r => r.Id == id);

        if (row.BlobDeletedDate != null) return Task.FromResult(false);

        row.DeleteAfterDeploy = false;

        return Task.FromResult(true);
    }
}

internal sealed class InMemoryBlobStore : IPackageBlobStore
{
    public Dictionary<string, byte[]> Blobs { get; } = new();

    public int Puts { get; private set; }

    public string Kind => "Memory";

    /// <summary>Runs on every write, so a test can see what was going on around it.</summary>
    public Action OnPut { get; set; }

    public Task PutAsync(string key, Stream content, CancellationToken ct)
    {
        Puts++;
        OnPut?.Invoke();

        using var copy = new MemoryStream();

        content.CopyTo(copy);
        Blobs[key] = copy.ToArray();

        return Task.CompletedTask;
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken ct)
    {
        return Blobs.TryGetValue(key, out var bytes) ? Task.FromResult<Stream>(new MemoryStream(bytes)) : throw new PackageBlobNotFoundException(key);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(Blobs.ContainsKey(key));

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        Blobs.Remove(key);

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string prefix, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var key in Blobs.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            yield return key;

        await Task.CompletedTask;
    }
}

internal sealed class FakeBlobStoreRegistry(InMemoryBlobStore store) : IPackageBlobStoreRegistry
{
    public List<int> Resolved { get; } = new();

    public Task<IPackageBlobStore> ResolveAsync(int storeId, CancellationToken ct)
    {
        Resolved.Add(storeId);

        return Task.FromResult<IPackageBlobStore>(store);
    }

    public Task<IPackageBlobStore> ResolveDefaultAsync(CancellationToken ct) => throw new NotSupportedException("the push resolves the default store through its id so the id can be recorded");
}

internal sealed class FakeFeedLocator(ExternalFeed feed) : IBuiltInFeedLocator
{
    public Task<ExternalFeed> GetAsync(int spaceId, CancellationToken ct) => spaceId == feed.SpaceId ? Task.FromResult(feed) : throw new BuiltInFeedNotFoundException(spaceId);
}

internal sealed class FakeUsage : IBuiltInPackageUsage
{
    public HashSet<(string PackageId, string Version)> Selected { get; } = new();

    public Task<bool> IsVersionSelectedByReleaseAsync(int feedId, string packageId, string version, CancellationToken ct)
    {
        return Task.FromResult(Selected.Any(s => string.Equals(s.PackageId, packageId, StringComparison.OrdinalIgnoreCase) && s.Version == version));
    }
}

internal sealed class FakeRules(string template = PackageVersioning.DefaultTemplate, bool isDefault = false) : IPackageVersionRuleService
{
    public List<string> AskedFor { get; } = new();

    public Task<PackageVersionRuleDto> GetEffectiveRuleAsync(int? spaceId, int feedId, string packageId, CancellationToken ct)
    {
        AskedFor.Add(packageId);

        return Task.FromResult(new PackageVersionRuleDto { FeedId = feedId, PackageId = packageId, VersionTemplate = template, IsDefault = isDefault });
    }

    public Task<PackageVersionRuleDto> SetRuleAsync(Squid.Message.Commands.PackageVersioning.SetPackageVersionRuleCommand command, CancellationToken ct) => throw new NotSupportedException();

    public Task<List<PackageVersionRuleDto>> ListRulesAsync(int? spaceId, int feedId, CancellationToken ct) => throw new NotSupportedException();

    public Task<Squid.Message.Response.PagedResult<PackageVersionRuleDto>> ListRulePageAsync(Squid.Message.Requests.PackageVersioning.PackageVersionRuleListRequest request, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>Wraps the real assigner and remembers every call, so a test can say a version was (not) assigned and with which template and package id.</summary>
internal sealed class SpyAssigner(IPackageVersionAssigner inner) : IPackageVersionAssigner
{
    public List<(string Template, VersionTokenContext Context)> Assigns { get; } = new();

    public Task<string> AssignAsync(string template, VersionTokenContext context, CancellationToken ct)
    {
        Assigns.Add((template, context));

        return inner.AssignAsync(template, context, ct);
    }

    public Task<string> PreviewAsync(string template, VersionTokenContext sample, CancellationToken ct) => inner.PreviewAsync(template, sample, ct);
}

/// <summary>Runs the work straight away, remembering which files were locked and whether the work ran while the lock was held.</summary>
internal sealed class RecordingBlobLock : IBuiltInBlobLock
{
    public List<(int StoreId, string BlobKey)> Locked { get; } = new();

    public bool Held { get; private set; }

    public async Task RunAsync(int storeId, string blobKey, Func<Task> work, CancellationToken ct)
    {
        Locked.Add((storeId, blobKey));
        Held = true;

        try
        {
            await work();
        }
        finally
        {
            Held = false;
        }
    }
}

/// <summary>Everything a push needs, in memory, wired the way the container wires it.</summary>
internal sealed class PushHarness
{
    public const int SpaceId = 3;

    public ExternalFeed Feed { get; } = new() { Id = 11, SpaceId = SpaceId, FeedType = BuiltInFeed.FeedType, Name = "Built-in feed" };

    public FakeBuiltInPackageDataProvider Packages { get; } = new();

    public InMemoryBlobStore Blobs { get; } = new();

    public FakeBlobStoreRegistry Registry { get; }

    public RecordingBlobLock BlobLock { get; } = new();

    public FakeUsage Usage { get; } = new();

    public FakeRules Rules { get; set; } = new();

    public FakePackageStoreDataProvider Stores { get; } = new();

    public FakeCounterStore Counter { get; } = new();

    public SpyAssigner Assigner { get; }

    /// <summary>The inspectors a push runs: the real ones, unless a test swaps them.</summary>
    public List<IPackageInspector> Inspectors { get; set; } = [new FileMarkerInspector(), new NodeInspector(), new SquidYamlInspector()];

    public PushHarness()
    {
        Registry = new FakeBlobStoreRegistry(Blobs);
        Assigner = new SpyAssigner(VersioningTestContexts.AssignerWith(Counter, TimeProvider.System));

        Stores.Seed("Local disk", "FileSystem", isDefault: true);
    }

    public Squid.Core.Services.Publishing.PublicValueChecks.IPublicValueHasher Hasher { get; set; } = Squid.UnitTests.Services.Publishing.PublicValueChecks.PublicValueTestSupport.HasherWith("a key");

    public BuiltInPackagePushService Service(Squid.Core.Services.Identity.ICurrentUser user = null)
    {
        return new BuiltInPackagePushService(new BuiltInPackageCatalog(new FakeFeedLocator(Feed), Packages), new BuiltInUploadAcceptor(new BuiltInArchiveVerifier(new PackageInspectionService(Inspectors))), new BuiltInVersionResolver(Assigner, Rules), new BuiltInBlobWriter(Stores, Registry), new BuiltInPackageRecorder(Packages, Usage, user, Hasher, TimeProvider.System), BlobLock);
    }

    public static Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageCommand Push(byte[] bytes, string fileName = "Acme.Web.1.0.0.zip", string packageId = null, string version = null, bool replace = false, bool deleteAfterDeploy = false)
    {
        return new Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageCommand { SpaceId = SpaceId, FileName = fileName, PackageId = packageId, Version = version, Replace = replace, DeleteAfterDeploy = deleteAfterDeploy, Content = new MemoryStream(bytes) };
    }
}
