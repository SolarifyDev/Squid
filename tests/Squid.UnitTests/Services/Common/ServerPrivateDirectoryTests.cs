using System.IO;
using Env = System.Environment;
using Squid.Core.Services.Common;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Common;

/// <summary>
/// A directory the server (root) writes into must not be one a script running as squid-runner created first or swapped for a link. Real file system for symlinks, modes and
/// existing folders; a directory owned by another user is simulated through the owner lookup, because it cannot be made without being root (the Docker e2e makes a real one).
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class ServerPrivateDirectoryTests : IDisposable
{
    private const uint Server = 0;
    private const uint Runner = 990;

    private static readonly UnixFileMode Wide = (UnixFileMode)0x1FF;

    private readonly string _parent = Path.Combine(Path.GetTempPath(), "squid-private-dir-" + Guid.NewGuid().ToString("N"));

    public ServerPrivateDirectoryTests() => Directory.CreateDirectory(_parent);

    public void Dispose() => Directory.Delete(_parent, recursive: true);

    private static ServerPrivateDirectory.UnixFacts Facts(Func<string, uint?> ownerOf = null) => new(Server, ownerOf ?? (_ => Server));

    private string Resolve(string name, UnixFileMode mode = ServerPrivateDirectory.OwnerOnly, ServerPrivateDirectory.UnixFacts facts = null) => ServerPrivateDirectory.ResolveIn(_parent, name, mode, facts ?? Facts());

    // === Created fresh ===

    [Fact]
    public void Resolve_Missing_CreatesItOwnerOnly_AtThePlainName()
    {
        var path = Resolve("squid-packages");

        path.ShouldBe(Path.Combine(_parent, "squid-packages"), "the plain name earlier versions used, so sweeps and in-flight data still find it");
        File.GetUnixFileMode(path).ShouldBe(ServerPrivateDirectory.OwnerOnly);
    }

    [Fact]
    public void Resolve_ScriptWorkRootMode_StaysTraversableButNotListable()
    {
        const UnixFileMode traversable = ServerPrivateDirectory.OwnerOnly | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

        var path = Resolve("squid-exec", traversable);

        File.GetUnixFileMode(path).ShouldBe(traversable);
    }

    // === Non-breaking: what an earlier version made is still used ===

    [Fact]
    public void Resolve_ExistingFolderOwnedByTheServer_IsKept_WithItsContent_AndTightened()
    {
        var existing = Path.Combine(_parent, "squid-packages");
        Directory.CreateDirectory(Path.Combine(existing, "12", "abc"));
        File.WriteAllText(Path.Combine(existing, "12", "abc", "p.zip"), "kept");
        File.SetUnixFileMode(existing, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        var path = Resolve("squid-packages");

        path.ShouldBe(existing);
        File.ReadAllText(Path.Combine(existing, "12", "abc", "p.zip")).ShouldBe("kept");
        File.GetUnixFileMode(existing).ShouldBe(ServerPrivateDirectory.OwnerOnly, "a world-readable folder from an earlier version is closed to others, not abandoned");
    }

    [Fact]
    public void Resolve_IsStableAcrossCalls_ForTheSameFolder()
    {
        Resolve("squid-packages").ShouldBe(Resolve("squid-packages"));
    }

    // === Hostile: the folder was planted ===

    [Fact]
    public void Resolve_PlainNameIsASymlink_IsNotUsed_AndNothingIsCreatedThroughIt()
    {
        var attacker = Path.Combine(_parent, "attacker-controlled");
        Directory.CreateDirectory(attacker);
        Directory.CreateSymbolicLink(Path.Combine(_parent, "squid-packages"), attacker);

        var path = Resolve("squid-packages");

        path.ShouldNotBe(Path.Combine(_parent, "squid-packages"));
        new DirectoryInfo(path).LinkTarget.ShouldBeNull();
        Directory.GetFileSystemEntries(attacker).ShouldBeEmpty();
    }

    [Fact]
    public void Resolve_PlainNameOwnedByAnotherUser_IsNotUsed_TheNextCandidateIs()
    {
        var planted = Path.Combine(_parent, "squid-packages");
        Directory.CreateDirectory(planted);

        var path = Resolve("squid-packages", facts: Facts(p => p == planted ? Runner : Server));

        path.ShouldBe(Path.Combine(_parent, $"squid-packages-{Server}"), "the per-user name is tried before a random one, so it survives a restart");
        File.GetUnixFileMode(path).ShouldBe(ServerPrivateDirectory.OwnerOnly);
        Directory.GetFileSystemEntries(planted).ShouldBeEmpty();
    }

    [Fact]
    public void Resolve_PlainAndPerUserNamesBothPlanted_FallsBackToARandomName()
    {
        Directory.CreateDirectory(Path.Combine(_parent, "squid-packages"));
        Directory.CreateDirectory(Path.Combine(_parent, $"squid-packages-{Server}"));

        var path = Resolve("squid-packages", facts: Facts(p => Path.GetFileName(p).StartsWith("squid-packages-", StringComparison.Ordinal) && Path.GetFileName(p).Length == "squid-packages-".Length + 32 ? Server : Runner));

        Path.GetFileName(path).Length.ShouldBe("squid-packages-".Length + 32);
        File.GetUnixFileMode(path).ShouldBe(ServerPrivateDirectory.OwnerOnly);
    }

    [Fact]
    public void Resolve_PlainNameIsAFile_UsesAnotherName()
    {
        File.WriteAllText(Path.Combine(_parent, "squid-packages"), "not a directory");

        var path = Resolve("squid-packages");

        Directory.Exists(path).ShouldBeTrue();
        path.ShouldNotBe(Path.Combine(_parent, "squid-packages"));
    }

    // === Levels under the root: <deployment>/<hash> ===

    [Fact]
    public void EnsureTree_CreatesEveryLevelOwnerOnly()
    {
        var root = Resolve("squid-packages");

        var leaf = ServerPrivateDirectory.EnsureTree(root, Facts(), "42", "deadbeef");

        leaf.ShouldBe(Path.Combine(root, "42", "deadbeef"));
        File.GetUnixFileMode(Path.Combine(root, "42")).ShouldBe(ServerPrivateDirectory.OwnerOnly);
        File.GetUnixFileMode(leaf).ShouldBe(ServerPrivateDirectory.OwnerOnly);
    }

    [Fact]
    public void EnsureTree_ALevelIsASymlink_Throws_AndNothingIsCreatedThroughIt()
    {
        var root = Resolve("squid-packages");
        var attacker = Path.Combine(_parent, "attacker-controlled");
        Directory.CreateDirectory(attacker);
        Directory.CreateSymbolicLink(Path.Combine(root, "42"), attacker);

        Should.Throw<PrivateDirectoryException>(() => ServerPrivateDirectory.EnsureTree(root, Facts(), "42", "deadbeef")).Reason.ShouldContain("symbolic link");

        Directory.GetFileSystemEntries(attacker).ShouldBeEmpty();
    }

    [Fact]
    public void EnsureTree_ALevelWasPreCreatedByAnotherUser_Throws()
    {
        var root = Resolve("squid-packages");
        var planted = Path.Combine(root, "42");
        Directory.CreateDirectory(planted);

        Should.Throw<PrivateDirectoryException>(() => ServerPrivateDirectory.EnsureTree(root, Facts(p => p == planted ? Runner : Server), "42", "deadbeef")).Reason.ShouldContain("990");
    }

    [Fact]
    public void EnsureTree_ALevelTheServerMadeEarlier_IsAccepted_ForAnInFlightDeployment()
    {
        var root = Resolve("squid-packages");
        Directory.CreateDirectory(Path.Combine(root, "42", "deadbeef"));
        File.SetUnixFileMode(Path.Combine(root, "42"), Wide);

        Should.NotThrow(() => ServerPrivateDirectory.EnsureTree(root, Facts(), "42", "deadbeef"));

        File.GetUnixFileMode(Path.Combine(root, "42")).ShouldBe(ServerPrivateDirectory.OwnerOnly);
    }

    // === Files root writes ===

    [Fact]
    public void EnsureNotLink_ASymlink_Throws_AMissingOrRegularFile_DoesNot()
    {
        var victim = Path.Combine(_parent, "victim");
        File.WriteAllText(victim, "original");
        var link = Path.Combine(_parent, "link");
        File.CreateSymbolicLink(link, victim);
        var regular = Path.Combine(_parent, "regular");
        File.WriteAllText(regular, "x");

        Should.Throw<PrivateDirectoryException>(() => ServerPrivateDirectory.EnsureNotLink(link));
        Should.NotThrow(() => ServerPrivateDirectory.EnsureNotLink(regular));
        Should.NotThrow(() => ServerPrivateDirectory.EnsureNotLink(Path.Combine(_parent, "missing")));
    }

    // === The real owner lookup (Linux; elsewhere the owner check is skipped and the other checks still apply) ===

    [Fact]
    public void RealOwnerLookup_OnLinux_ReportsTheServersOwnUserForADirectoryItMade()
    {
        if (!OperatingSystem.IsLinux()) return;

        var facts = ServerPrivateDirectory.UnixFacts.Current;
        var made = Path.Combine(_parent, "owned-by-me");

        Directory.CreateDirectory(made);

        facts.OwnerOf(made).ShouldBe(facts.Euid, "the statx struct offset is wrong if this fails: every own directory would be rejected");
    }

    [Fact]
    public void RealOwnerLookup_OfALink_ReportsTheLinkNotItsTarget()
    {
        if (!OperatingSystem.IsLinux()) return;

        var target = Path.Combine(_parent, "target");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(Path.Combine(_parent, "link"), target);

        ServerPrivateDirectory.UnixFacts.Current.OwnerOf(Path.Combine(_parent, "link")).ShouldNotBeNull();
        ServerPrivateDirectory.UnixFacts.Current.OwnerOf(Path.Combine(_parent, "does-not-exist")).ShouldBeNull();
    }

    // === The process-wide entry point ===

    [Fact]
    public void Resolve_PublicEntryPoint_UsesTheTempDirectory_AndRemembersTheAnswer()
    {
        var original = Env.GetEnvironmentVariable("TMPDIR");

        try
        {
            Env.SetEnvironmentVariable("TMPDIR", _parent);

            var first = ServerPrivateDirectory.Resolve("squid-public-entry");

            first.ShouldBe(Path.Combine(_parent, "squid-public-entry"));
            ServerPrivateDirectory.Resolve("squid-public-entry").ShouldBe(first);
            File.GetUnixFileMode(first).ShouldBe(ServerPrivateDirectory.OwnerOnly);
        }
        finally
        {
            Env.SetEnvironmentVariable("TMPDIR", original);
        }
    }
}
