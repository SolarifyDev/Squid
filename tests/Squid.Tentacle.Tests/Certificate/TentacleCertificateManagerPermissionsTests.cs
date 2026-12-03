using System;
using System.IO;
using Squid.Tentacle.Certificate;
using Squid.Tentacle.Security;
using Squid.Tentacle.Tests.Support;

namespace Squid.Tentacle.Tests.Certificate;

/// <summary>
/// The identity files the manager writes are owner-only (seam: removing a Harden call site in the manager turns these red), a pre-existing
/// world-readable install is tightened without its content changing, and the agent still loads the very same identity afterwards.
/// Unix mode bits only; on Windows the ACL variant is covered by the platform permission manager's own tests.
/// </summary>
[Trait("Category", TentacleTestCategories.Core)]
public sealed class TentacleCertificateManagerPermissionsTests : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode WorldReadable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private readonly string _certsPath = Path.Combine(Path.GetTempPath(), $"squid-cert-perm-{Guid.NewGuid():N}");

    public TentacleCertificateManagerPermissionsTests() => Directory.CreateDirectory(_certsPath);

    public void Dispose()
    {
        try { if (Directory.Exists(_certsPath)) Directory.Delete(_certsPath, recursive: true); }
        catch { /* best-effort */ }
    }

    private string Path_(string name) => Path.Combine(_certsPath, name);

    private static IMachineKeyEncryptor Encryptor() => new MachineIdKeyEncryptor("test-machine-id");

    [Theory]
    [InlineData(false, new[] { "tentacle-cert.pfx", "subscription-id" })]
    [InlineData(true, new[] { "tentacle-cert.pfx", "tentacle-cert.pfx.pwd", "subscription-id" })]
    public void NewIdentity_FilesAreOwnerOnly(bool withEncryptor, string[] files)
    {
        if (OperatingSystem.IsWindows()) return;

        var mgr = new TentacleCertificateManager(_certsPath, withEncryptor ? Encryptor() : null);

        mgr.LoadOrCreateCertificate();
        mgr.LoadOrCreateSubscriptionId();

        foreach (var f in files)
            File.GetUnixFileMode(Path_(f)).ShouldBe(OwnerOnly, $"{f} must be 0600");
    }

    [Fact]
    public void ExistingWorldReadableInstall_IsTightened_ContentAndIdentityUnchanged()
    {
        if (OperatingSystem.IsWindows()) return;

        var enc = Encryptor();
        var first = new TentacleCertificateManager(_certsPath, enc);
        var thumbprint = first.LoadOrCreateCertificate().Thumbprint;
        var id = first.LoadOrCreateSubscriptionId();

        foreach (var f in new[] { "tentacle-cert.pfx", "tentacle-cert.pfx.pwd", "subscription-id" })
            File.SetUnixFileMode(Path_(f), WorldReadable);

        var before = new[] { "tentacle-cert.pfx", "tentacle-cert.pfx.pwd", "subscription-id" }.Select(f => File.ReadAllBytes(Path_(f))).ToArray();

        var second = new TentacleCertificateManager(_certsPath, enc);
        second.LoadOrCreateCertificate().Thumbprint.ShouldBe(thumbprint);
        second.LoadOrCreateSubscriptionId().ShouldBe(id);

        var names = new[] { "tentacle-cert.pfx", "tentacle-cert.pfx.pwd", "subscription-id" };

        for (var i = 0; i < names.Length; i++)
        {
            File.GetUnixFileMode(Path_(names[i])).ShouldBe(OwnerOnly, $"{names[i]} must be tightened on startup");
            File.ReadAllBytes(Path_(names[i])).ShouldBe(before[i], $"{names[i]} content must not be rewritten");
        }
    }

    [Fact]
    public void LegacyInstallWithoutEncryptor_IsTightenedToo()
    {
        if (OperatingSystem.IsWindows()) return;

        var legacy = new TentacleCertificateManager(_certsPath);
        var thumbprint = legacy.LoadOrCreateCertificate().Thumbprint;
        legacy.LoadOrCreateSubscriptionId();

        File.SetUnixFileMode(Path_("tentacle-cert.pfx"), WorldReadable);
        File.SetUnixFileMode(Path_("subscription-id"), WorldReadable);

        var reopened = new TentacleCertificateManager(_certsPath);
        reopened.LoadOrCreateCertificate().Thumbprint.ShouldBe(thumbprint);
        reopened.LoadOrCreateSubscriptionId();

        File.GetUnixFileMode(Path_("tentacle-cert.pfx")).ShouldBe(OwnerOnly);
        File.GetUnixFileMode(Path_("subscription-id")).ShouldBe(OwnerOnly);
    }

    [Fact]
    public void ReadOnlyDirectory_StillLoadsExistingIdentity_NeverCrashes()
    {
        if (OperatingSystem.IsWindows()) return;

        var mgr = new TentacleCertificateManager(_certsPath, Encryptor());
        var thumbprint = mgr.LoadOrCreateCertificate().Thumbprint;
        var id = mgr.LoadOrCreateSubscriptionId();

        // A read-only mounted secret/volume: files and directory not writable by anyone.
        foreach (var f in Directory.GetFiles(_certsPath))
            File.SetUnixFileMode(f, UnixFileMode.UserRead);

        File.SetUnixFileMode(_certsPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try
        {
            var reopened = new TentacleCertificateManager(_certsPath, Encryptor());

            reopened.LoadOrCreateCertificate().Thumbprint.ShouldBe(thumbprint);
            reopened.LoadOrCreateSubscriptionId().ShouldBe(id);
        }
        finally
        {
            File.SetUnixFileMode(_certsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
