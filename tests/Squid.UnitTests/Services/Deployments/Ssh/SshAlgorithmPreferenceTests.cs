using System.Linq;
using System.Collections.Generic;
using Renci.SshNet;
using Squid.Core.Services.DeploymentExecution.Ssh;

namespace Squid.UnitTests.Services.Deployments.Ssh;

public class SshAlgorithmPreferenceTests
{
    private static ConnectionInfo NewConnectionInfo() => new("h", 22, "u", new PasswordAuthenticationMethod("u", "p"));

    [Fact]
    public void PreferModern_RemovesNothing_ItOnlyReorders()
    {
        var info = NewConnectionInfo();
        var kex = info.KeyExchangeAlgorithms.Keys.ToList();
        var enc = info.Encryptions.Keys.ToList();
        var mac = info.HmacAlgorithms.Keys.ToList();

        SshAlgorithmPreference.PreferModern(info);

        info.KeyExchangeAlgorithms.Keys.OrderBy(k => k).ShouldBe(kex.OrderBy(k => k));
        info.Encryptions.Keys.OrderBy(k => k).ShouldBe(enc.OrderBy(k => k));
        info.HmacAlgorithms.Keys.OrderBy(k => k).ShouldBe(mac.OrderBy(k => k));
    }

    [Theory]
    [InlineData("aes128-cbc")]
    [InlineData("aes192-cbc")]
    [InlineData("aes256-cbc")]
    [InlineData("3des-cbc")]
    public void LegacyCiphers_AreStillOffered_AfterTheModernOnes(string legacy)
    {
        var info = NewConnectionInfo();

        SshAlgorithmPreference.PreferModern(info);

        var order = info.Encryptions.Keys.ToList();
        order.ShouldContain(legacy);
        order.IndexOf(legacy).ShouldBeGreaterThan(order.IndexOf("aes128-ctr"));
    }

    [Theory]
    [InlineData("diffie-hellman-group1-sha1")]
    [InlineData("diffie-hellman-group14-sha1")]
    [InlineData("diffie-hellman-group-exchange-sha1")]
    public void LegacyKeyExchanges_AreStillOffered_AfterTheModernOnes(string legacy)
    {
        var info = NewConnectionInfo();

        SshAlgorithmPreference.PreferModern(info);

        var order = info.KeyExchangeAlgorithms.Keys.ToList();
        order.ShouldContain(legacy);
        order.IndexOf(legacy).ShouldBeGreaterThan(order.IndexOf("curve25519-sha256"));
        order.IndexOf(legacy).ShouldBeGreaterThan(order.IndexOf("diffie-hellman-group14-sha256"));
    }

    [Fact]
    public void Sha1Mac_IsStillOffered_AfterEverySha2One()
    {
        var info = NewConnectionInfo();

        SshAlgorithmPreference.PreferModern(info);

        var order = info.HmacAlgorithms.Keys.ToList();
        order.ShouldContain("hmac-sha1");
        order.IndexOf("hmac-sha1").ShouldBeGreaterThan(order.IndexOf("hmac-sha2-256"));
        order.IndexOf("hmac-sha1").ShouldBeGreaterThan(order.IndexOf("hmac-sha2-512-etm@openssh.com"));
    }

    [Fact]
    public void Preferred_AreFirst_InPreferenceOrder()
    {
        var info = NewConnectionInfo();

        SshAlgorithmPreference.PreferModern(info);

        info.Encryptions.Keys.Take(3).ShouldBe(new[] { "chacha20-poly1305@openssh.com", "aes256-gcm@openssh.com", "aes128-gcm@openssh.com" });
        info.HmacAlgorithms.Keys.Take(2).ShouldBe(new[] { "hmac-sha2-512-etm@openssh.com", "hmac-sha2-256-etm@openssh.com" });
        info.KeyExchangeAlgorithms.Keys.First().ShouldBe(SshAlgorithmPreference.KeyExchange.First(k => info.KeyExchangeAlgorithms.ContainsKey(k)));
    }

    [Fact]
    public void HostKeyAlgorithms_KeepTheirOrder_SoAHostKeepsPresentingTheKeyThatWasRecorded()
    {
        var info = NewConnectionInfo();
        var before = info.HostKeyAlgorithms.Keys.ToList();

        SshAlgorithmPreference.PreferModern(info);

        info.HostKeyAlgorithms.Keys.ShouldBe(before, "this SSH.NET's own order is the pinned one; if an upgrade changes it, this fails and the pin below must be revisited on purpose");
        info.HostKeyAlgorithms.Keys.ShouldBe(SshAlgorithmPreference.HostKey);
    }

    [Fact]
    public void PreferModern_IsIdempotent()
    {
        var info = NewConnectionInfo();
        SshAlgorithmPreference.PreferModern(info);
        var once = (info.Encryptions.Keys.ToList(), info.HmacAlgorithms.Keys.ToList(), info.KeyExchangeAlgorithms.Keys.ToList());

        SshAlgorithmPreference.PreferModern(info);

        info.Encryptions.Keys.ShouldBe(once.Item1);
        info.HmacAlgorithms.Keys.ShouldBe(once.Item2);
        info.KeyExchangeAlgorithms.Keys.ShouldBe(once.Item3);
    }

    [Fact]
    public void MoveToFront_IgnoresNamesTheLibraryDoesNotHave_AndKeepsTheRestInTheirOrder()
    {
        var algorithms = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2, ["c"] = 3, ["d"] = 4 };

        SshAlgorithmPreference.MoveToFront(algorithms, new[] { "zzz", "c", "yyy", "a" });

        algorithms.Keys.ShouldBe(new[] { "c", "a", "b", "d" });
        algorithms["c"].ShouldBe(3);
    }

    [Fact]
    public void TheFactory_AppliesIt_ToEveryScopeItCreates()
    {
        var scope = new SshConnectionFactory().CreateScope(new SshConnectionInfo("h", 22, "u", null, null, "pw", null, TimeSpan.FromSeconds(5)));

        var info = (ConnectionInfo)typeof(SshConnectionScope).GetField("_connectionInfo", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(scope)!;

        info.Encryptions.Keys.First().ShouldBe("chacha20-poly1305@openssh.com");
    }
}
