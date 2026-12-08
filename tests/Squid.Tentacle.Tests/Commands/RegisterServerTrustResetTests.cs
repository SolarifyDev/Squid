using Shouldly;
using Squid.Tentacle.Certificate;
using Squid.Tentacle.Commands;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Instance;
using Squid.Tentacle.Tests.Support;
using Xunit;

namespace Squid.Tentacle.Tests.Commands;

/// <summary>
/// <c>register --force</c> against a different Squid server must not carry over what the previous server announced or retired:
/// server-trust.json belongs to one server. Registering again with the SAME server keeps it.
/// </summary>
[Trait("Category", TentacleTestCategories.Core)]
public sealed class RegisterServerTrustResetTests : IDisposable
{
    private const string OldServer = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string OldNext = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private const string OtherServer = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"squid-reg-reset-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void RegisteringAgainstADifferentServer_ForgetsWhatThePreviousServerAnnounced()
    {
        SeedAnnounced();

        Register(OtherServer);

        File.Exists(TrustFile).ShouldBeFalse("the announced and retired thumbprints belonged to the previous server");
    }

    [Theory]
    [InlineData(OldServer)]
    [InlineData(OldNext)]
    public void RegisteringAgainstTheSameServer_KeepsWhatItAnnounced(string registeredThumbprint)
    {
        SeedAnnounced();

        Register(registeredThumbprint);

        File.Exists(TrustFile).ShouldBeTrue();
        new ServerTrustStore(_dir).LoadState().Retired.ShouldBe(new[] { OldServer.Replace('A', 'D') });
    }

    [Fact]
    public void RegisteringWithoutAnyAnnouncement_ChangesNothing_AndCreatesNothing()
    {
        Register(OtherServer);

        File.Exists(TrustFile).ShouldBeFalse();
        File.ReadAllText(ConfigPath).ShouldContain(OtherServer);
    }

    [Fact]
    public void AnAgentThatNamesNoServerThumbprint_KeepsItsFile()
    {
        SeedAnnounced();

        Register(string.Empty);

        File.Exists(TrustFile).ShouldBeTrue("nothing says the server changed");
    }

    private string TrustFile => Path.Combine(_dir, ServerTrustStore.FileName);

    private string ConfigPath => Path.Combine(_dir, "config.json");

    private void SeedAnnounced()
    {
        Directory.CreateDirectory(_dir);

        var state = new ServerTrustState { Retired = { OldServer.Replace('A', 'D') } };
        state.AnnouncedBy[OldServer] = new List<string> { OldServer, OldNext };

        new ServerTrustStore(_dir).Save(state);
    }

    private void Register(string serverThumbprint)
    {
        Directory.CreateDirectory(_dir);

        var settings = new TentacleSettings { CertsPath = _dir, ServerCertificate = string.Empty };
        var instance = new InstanceRecord { Name = "Default", ConfigPath = ConfigPath };

        RegisterCommand.PersistSettings(instance, settings, "sub-1", serverThumbprint);
    }
}
