using Shouldly;
using Squid.Tentacle.Certificate;
using Squid.Tentacle.Tests.Support;
using Xunit;

namespace Squid.Tentacle.Tests.Certificate;

[Trait("Category", TentacleTestCategories.Core)]
public sealed class ServerTrustSetTests : IDisposable
{
    private const string A = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string B = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private const string C = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"squid-trustset-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Effective_IsConfiguredFirst_ThenAnnounced_WithoutDuplicates()
    {
        var trust = NewSet();
        trust.SetConfigured(new[] { A });
        trust.Apply(A, new[] { B }, Array.Empty<string>());

        trust.Effective.ShouldBe(new[] { A, B });
    }

    [Fact]
    public void NothingAnnounced_EffectiveIsExactlyTheConfiguredList()
    {
        var trust = NewSet();

        trust.SetConfigured(new[] { "OLD-A", "OLD-B" });

        trust.Effective.ShouldBe(new[] { "OLD-A", "OLD-B" }, "an agent that never rotated trusts exactly what it did before");
    }

    [Fact]
    public void Apply_ReplacesTheAnnouncedSet_RatherThanAccumulating()
    {
        var trust = NewSet();
        trust.SetConfigured(new[] { A });
        trust.Apply(A, new[] { B }, Array.Empty<string>());

        trust.Apply(B, new[] { C }, Array.Empty<string>());

        trust.Announced.ShouldBe(new[] { B, C });
    }

    [Fact]
    public void Apply_RetiresFromBothConfiguredAndAnnounced_ButNeverTheCurrent()
    {
        var trust = NewSet();
        trust.SetConfigured(new[] { A });
        trust.Apply(A, new[] { B }, Array.Empty<string>());

        trust.Apply(B, Array.Empty<string>(), new[] { A, B });

        trust.Effective.ShouldBe(new[] { B });
    }

    [Fact]
    public void Apply_PersistsOnlyWhenSomethingChanged()
    {
        var store = new ServerTrustStore(_dir);
        var trust = new ServerTrustSet(store);

        trust.Apply(A, new[] { B }, Array.Empty<string>()).ShouldBeTrue();
        File.Delete(Path.Combine(_dir, ServerTrustStore.FileName));

        trust.Apply(A, new[] { B }, Array.Empty<string>()).ShouldBeFalse();
        File.Exists(Path.Combine(_dir, ServerTrustStore.FileName)).ShouldBeFalse("an unchanged announcement must not rewrite the file");
    }

    [Fact]
    public void Apply_RejectsAnAnnouncementWithoutAValidCurrentThumbprint()
    {
        var trust = NewSet();

        trust.Apply("junk", new[] { B }, Array.Empty<string>()).ShouldBeFalse();

        trust.Announced.ShouldBeEmpty();
    }

    [Fact]
    public void Store_RoundTrips_AndAnUnwritablePathDoesNotThrow()
    {
        new ServerTrustStore(_dir).Save(new[] { A, B });

        new ServerTrustStore(_dir).Load().ShouldBe(new[] { A, B });

        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "x");

        Should.NotThrow(() => new ServerTrustStore(Path.Combine(blocker, "sub")).Save(new[] { A }));
    }

    [Fact]
    public void Retired_IsPersisted_AndSubtractedFromTheConfiguredThumbprintAfterARestart()
    {
        var first = NewSet();
        first.SetConfigured(new[] { A });
        first.Apply(A, new[] { B }, Array.Empty<string>());
        first.Apply(B, Array.Empty<string>(), new[] { A });

        var restarted = NewSet();
        restarted.SetConfigured(new[] { A });

        restarted.Effective.ShouldBe(new[] { B }, "the configuration still names A, but the server retired it");
        restarted.Retired.ShouldBe(new[] { A });
    }

    [Fact]
    public void Retired_IsAlsoSubtractedOnAReload_WhoseNewConfigStillNamesIt()
    {
        var trust = NewSet();
        trust.SetConfigured(new[] { A });
        trust.Apply(B, Array.Empty<string>(), new[] { A });

        trust.SetConfigured(new[] { A, C });

        trust.Effective.ShouldBe(new[] { C, B });
    }

    [Fact]
    public void RetiringEverythingKnown_KeepsWhatWasTrusted_SoTheAgentNeverTrustsNothing()
    {
        var first = NewSet();
        first.SetConfigured(new[] { A });
        first.Apply(B, Array.Empty<string>(), new[] { A });
        File.Delete(Path.Combine(_dir, ServerTrustStore.FileName));
        new ServerTrustStore(_dir).Save(new ServerTrustState { Retired = { A } });

        var restarted = NewSet();
        restarted.SetConfigured(new[] { A });

        restarted.Effective.ShouldBe(new[] { A }, "subtracting the retired set would leave nothing; fail safe, keep the configured thumbprint");
    }

    [Fact]
    public void ARetiredThumbprint_TheServerAnnouncesAgain_IsTrustedAgain()
    {
        var trust = NewSet();
        trust.SetConfigured(new[] { C });
        trust.Apply(B, Array.Empty<string>(), new[] { A });

        trust.Apply(B, new[] { A }, Array.Empty<string>());

        trust.Retired.ShouldBeEmpty();
        trust.Effective.ShouldBe(new[] { C, B, A });
    }

    [Fact]
    public void FileWithoutRetired_OrInTheOldShape_LoadsAsBefore_AndStaysReadableByAnOlderBuild()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, ServerTrustStore.FileName), $"{{\"announced\":[\"{B}\"]}}");

        var trust = NewSet();
        trust.SetConfigured(new[] { A });

        trust.Effective.ShouldBe(new[] { A, B });

        trust.Apply(A, new[] { C }, Array.Empty<string>());

        File.ReadAllText(Path.Combine(_dir, ServerTrustStore.FileName)).ShouldContain("\"announced\":[", Case.Insensitive, "an older build reads the flat announced list");
    }

    private ServerTrustSet NewSet() => new(new ServerTrustStore(_dir));
}
