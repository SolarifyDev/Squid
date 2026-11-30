using System.Linq;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Machines;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Machines;

public class MachineChangesTests
{
    private static Machine Target(object endpoint, string name = "k8s") => new() { Name = name, Roles = "[\"web\"]", EnvironmentIds = "[1]", Endpoint = JsonSerializer.Serialize(endpoint) };

    [Fact]
    public void EndpointEdit_IsListedFieldByField_WithTheProxyPasswordMasked()
    {
        var before = Target(new KubernetesApiEndpointDto { ClusterUrl = "https://a", Namespace = "default", Proxy = new KubernetesApiEndpointProxyConfig { Host = "p", Port = "80", Password = "old-proxy-secret" } });
        var snapshot = MachineChanges.Capture(before);

        before.Name = "k8s-prod";
        before.Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = "https://b", Namespace = "default", Proxy = new KubernetesApiEndpointProxyConfig { Host = "p", Port = "80", Password = "new-proxy-secret" } });

        var changes = MachineChanges.Describe(snapshot, before, CommunicationStyle.KubernetesApi);

        changes.Select(c => c.Field).ShouldBe(new[] { "Name", "Endpoint.ClusterUrl", "Endpoint.Proxy.Password" }, ignoreOrder: true);
        changes.ShouldContain(c => c.Field == "Endpoint.ClusterUrl" && c.OldValue == "https://a" && c.NewValue == "https://b");

        var password = changes.Single(c => c.Field == "Endpoint.Proxy.Password");
        password.IsSecret.ShouldBeTrue();
        JsonSerializer.Serialize(changes).ShouldNotContain("proxy-secret");
    }

    [Fact]
    public void UnknownStyle_EndpointChange_IsRecordedWithoutValues()
    {
        var machine = new Machine { Name = "x", Endpoint = "{\"token\":\"a\"}" };
        var snapshot = MachineChanges.Capture(machine);

        machine.Endpoint = "{\"token\":\"b\"}";

        var change = MachineChanges.Describe(snapshot, machine, CommunicationStyle.Unknown).ShouldHaveSingleItem();
        change.Field.ShouldBe("Endpoint");
        change.IsSecret.ShouldBeTrue();
        change.OldValue.ShouldBeNull();
    }

    [Fact]
    public void NothingChanged_ListsNothing()
    {
        var machine = Target(new KubernetesApiEndpointDto { ClusterUrl = "https://a" });

        MachineChanges.Describe(MachineChanges.Capture(machine), machine, CommunicationStyle.KubernetesApi).ShouldBeEmpty();
    }

    [Fact]
    public void ProxyMerge_KeepsTheStoredPassword_WhenNotResent()
    {
        var stored = new KubernetesApiEndpointProxyConfig { Host = "p", Port = "80", Username = "u", Password = "secret" };

        var merged = MachineService.MergeKubernetesApiProxy(stored, new KubernetesApiEndpointProxyConfig { Port = "8080", Password = "" });

        merged.Host.ShouldBe("p");
        merged.Port.ShouldBe("8080");
        merged.Username.ShouldBe("u");
        merged.Password.ShouldBe("secret");
    }

    [Fact]
    public void ProxyMerge_ReplacesThePassword_WhenANewOneIsSent()
    {
        MachineService.MergeKubernetesApiProxy(new KubernetesApiEndpointProxyConfig { Host = "p", Password = "old" }, new KubernetesApiEndpointProxyConfig { Password = "new" }).Password.ShouldBe("new");
    }

    [Fact]
    public void ProxyMerge_EmptyHost_RemovesTheProxy()
    {
        MachineService.MergeKubernetesApiProxy(new KubernetesApiEndpointProxyConfig { Host = "p", Password = "old" }, new KubernetesApiEndpointProxyConfig { Host = "" }).ShouldBeNull();
    }

    [Fact]
    public void ProxyMerge_NotSent_KeepsTheStoredProxy()
    {
        var stored = new KubernetesApiEndpointProxyConfig { Host = "p" };

        MachineService.MergeKubernetesApiProxy(stored, null).ShouldBeSameAs(stored);
    }

    [Theory]
    [InlineData("Endpoint.ClusterUrl", true)]
    [InlineData("Endpoint.Proxy.Password", true)]
    [InlineData("Endpoint", true)]                 // an endpoint of unknown shape
    [InlineData("EnvironmentIds", true)]
    [InlineData("Name", false)]
    [InlineData("IsDisabled", false)]
    [InlineData("Roles", false)]
    [InlineData("MachinePolicyId", false)]
    [InlineData("EndpointNotes", false)]
    public void TouchesConnection_OnlyForTheEndpointOrTheEnvironments(string field, bool expected)
    {
        MachineChanges.TouchesConnection(new[] { new Squid.Message.Models.Events.DocumentFieldChange { Field = field } }).ShouldBe(expected);
    }

    [Fact]
    public void ResendingTheSameEndpoint_IsNoChange()
    {
        var endpoint = new KubernetesApiEndpointDto { ClusterUrl = "https://a", Namespace = "default", SkipTlsVerification = "False" };
        var machine = Target(endpoint);
        var snapshot = MachineChanges.Capture(machine);

        machine.Endpoint = JsonSerializer.Serialize(endpoint, new JsonSerializerOptions { WriteIndented = true });

        MachineChanges.TouchesConnection(MachineChanges.Describe(snapshot, machine, CommunicationStyle.KubernetesApi)).ShouldBeFalse();
    }
}
