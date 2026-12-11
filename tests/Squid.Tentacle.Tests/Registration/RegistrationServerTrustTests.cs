using Shouldly;
using Squid.Tentacle.Certificate;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Registration;
using Squid.Tentacle.Tests.Support;
using Xunit;

namespace Squid.Tentacle.Tests.Registration;

/// <summary>
/// The registration call is pinned to the server thumbprint(s) in config. After the server promotes a rotated certificate the
/// config still names the old one, so a restarting agent must also accept the thumbprints its server announced — but an agent
/// that never pinned must not suddenly start pinning (that would turn "accept + warn" into "reject" on a working install).
/// </summary>
[Trait("Category", TentacleTestCategories.Core)]
public sealed class RegistrationServerTrustTests : IDisposable
{
    private const string Old = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Next = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"squid-reg-trust-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void PinnedAgent_AlsoTrustsTheAnnouncedThumbprints()
    {
        new ServerTrustStore(_dir).Save(new[] { Next });

        Resolve(Old).ShouldBe(new[] { Old, Next });
    }

    [Fact]
    public void PinnedAgent_WithNothingAnnounced_TrustsExactlyWhatItDidBefore()
    {
        Resolve(Old).ShouldBe(new[] { Old });
    }

    [Fact]
    public void UnpinnedAgent_StaysUnpinned_EvenWhenSomethingWasAnnounced()
    {
        new ServerTrustStore(_dir).Save(new[] { Next });

        Resolve(string.Empty).ShouldBeEmpty("adding a pin to an unpinned agent would reject a certificate it accepts today");
    }

    [Fact]
    public void PinnedAgent_DoesNotTrustAThumbprintTheServerRetired_OnRegistrationEither()
    {
        var trust = new ServerTrustSet(new ServerTrustStore(_dir));
        trust.Apply(Next, Array.Empty<string>(), new[] { Old });

        Resolve(Old).ShouldBe(new[] { Next });
    }

    private IReadOnlyCollection<string> Resolve(string serverCertificate)
    {
        var client = new TentacleRegistrationClient(new TentacleSettings { ServerCertificate = serverCertificate, CertsPath = _dir }, "/api/register");

        return client.ResolveTrustedServerThumbprints();
    }
}
