using System;
using System.IO;
using Squid.Tentacle.Certificate;
using Squid.Tentacle.Platform;

namespace Squid.Tentacle.Tests.Certificate;

/// <summary>
/// The agent's identity files (PFX, .pwd, subscription-id) are owner-only. Non-breaking rules: root handing a file to the service user keeps
/// the service able to read it, an existing file is tightened WITHOUT rewriting it, and a path we cannot change (read-only mount, not ours)
/// is never a crash.
/// </summary>
public sealed class TentacleSecretFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "squid-secretfile-" + Guid.NewGuid().ToString("N"));

    public TentacleSecretFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string NewFile(string content = "secret")
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, content);

        return path;
    }

    [Fact]
    public void Harden_RealUnixFile_BecomesOwnerOnly_ContentUntouched()
    {
        if (OperatingSystem.IsWindows()) return;

        var path = NewFile("pfx-bytes");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var before = File.GetLastWriteTimeUtc(path);

        TentacleSecretFile.Harden(path);

        File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.ReadAllText(path).ShouldBe("pfx-bytes");
        File.GetLastWriteTimeUtc(path).ShouldBe(before, "tightening must not rewrite the file");
    }

    [Fact]
    public void Harden_MissingFile_IsANoOp()
    {
        var perms = new RecordingPermissions();

        Should.NotThrow(() => TentacleSecretFile.Harden(Path.Combine(_dir, "absent"), perms, new FakeServiceUsers { Elevated = true }));

        perms.Restricted.ShouldBeEmpty();
    }

    [Fact]
    public void Harden_PermissionFailure_IsSwallowed_SoAReadOnlyMountNeverCrashesTheAgent()
    {
        var path = NewFile();
        var perms = new RecordingPermissions { Throw = true };

        Should.NotThrow(() => TentacleSecretFile.Harden(path, perms, new FakeServiceUsers()));
    }

    [Fact]
    public void Harden_AsRootWithServiceUser_HandsFileToServiceUser()
    {
        var path = NewFile();
        var users = new FakeServiceUsers { Elevated = true, Exists = true };

        TentacleSecretFile.Harden(path, new RecordingPermissions(), users);

        users.Handed.ShouldBe(new[] { (path, "squid-tentacle") });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Harden_NotRootOrNoServiceUser_DoesNotChown(bool elevated, bool userExists)
    {
        var path = NewFile();
        var users = new FakeServiceUsers { Elevated = elevated, Exists = userExists };

        TentacleSecretFile.Harden(path, new RecordingPermissions(), users);

        users.Handed.ShouldBeEmpty();
    }

    [Fact]
    public void Harden_ChownFailure_DoesNotThrow()
    {
        var path = NewFile();
        var users = new FakeServiceUsers { Elevated = true, Exists = true, ChownSucceeds = false };

        Should.NotThrow(() => TentacleSecretFile.Harden(path, new RecordingPermissions(), users));
    }

    /// <summary>
    /// Tightening to 0600 while root still owns the file and THEN failing to hand it over would leave a root-owned 0600 file the
    /// service user cannot read. The handover therefore comes first.
    /// </summary>
    [Fact]
    public void Harden_HandsOverBeforeRestricting()
    {
        var path = NewFile();
        var order = new System.Collections.Generic.List<string>();
        var perms = new RecordingPermissions { OnRestrict = () => order.Add("restrict") };
        var users = new FakeServiceUsers { Elevated = true, Exists = true, OnChown = () => order.Add("chown") };

        TentacleSecretFile.Harden(path, perms, users);

        order.ShouldBe(new[] { "chown", "restrict" });
    }

    [Fact]
    public void Harden_WhenTheHandoverFails_DoesNotTighten_SoTheServiceUserKeepsAccess()
    {
        var path = NewFile();
        var perms = new RecordingPermissions();
        var users = new FakeServiceUsers { Elevated = true, Exists = true, ChownSucceeds = false };

        TentacleSecretFile.Harden(path, perms, users);

        perms.Restricted.ShouldBeEmpty("a root-owned file that could not be handed over must keep its readable mode");
    }

    [Fact]
    public void Harden_WhenTheHandoverFails_RealFileKeepsItsMode()
    {
        if (OperatingSystem.IsWindows()) return;

        var path = NewFile("pfx-bytes");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(path, mode);

        TentacleSecretFile.Harden(path, FilePermissionManagerFactory.Resolve(), new FakeServiceUsers { Elevated = true, Exists = true, ChownSucceeds = false });

        File.GetUnixFileMode(path).ShouldBe(mode);
        File.ReadAllText(path).ShouldBe("pfx-bytes");
    }

    [Fact]
    public void Harden_WhenTheHandoverSucceeds_TightensTheFileThatIsNowTheServiceUsers()
    {
        var path = NewFile();
        var perms = new RecordingPermissions();

        TentacleSecretFile.Harden(path, perms, new FakeServiceUsers { Elevated = true, Exists = true });

        perms.Restricted.ShouldBe(new[] { path });
    }

    private sealed class RecordingPermissions : IFilePermissionManager
    {
        public System.Collections.Generic.List<string> Restricted { get; } = new();
        public bool Throw { get; set; }
        public Action OnRestrict { get; set; }

        public void RestrictToOwner(string path, bool isDirectory = false)
        {
            if (Throw) throw new UnauthorizedAccessException("read-only");

            OnRestrict?.Invoke();
            Restricted.Add(path);
        }

        public void TrySetUnixMode(string path, UnixFileMode mode) { }
    }

    private sealed class FakeServiceUsers : IServiceUserProvider
    {
        public bool Elevated { get; set; }
        public bool Exists { get; set; }
        public bool ChownSucceeds { get; set; } = true;
        public Action OnChown { get; set; }
        public System.Collections.Generic.List<(string, string)> Handed { get; } = new();

        public string DefaultServiceUser => "squid-tentacle";
        public bool IsRunningElevated() => Elevated;
        public bool ServiceUserExists(string user) => Exists;

        public bool TrySetOwnership(string path, string user)
        {
            OnChown?.Invoke();
            Handed.Add((path, user));

            return ChownSucceeds;
        }
    }
}
