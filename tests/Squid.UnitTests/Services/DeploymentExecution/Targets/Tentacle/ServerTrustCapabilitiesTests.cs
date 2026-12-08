using System.Collections.Generic;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Message.Contracts.Tentacle;

namespace Squid.UnitTests.Services.DeploymentExecution.Targets.Tentacle;

/// <summary>
/// What an agent reports it trusts has to reach the persisted capabilities (the operator's rotation view reads it from there, on any pod).
/// Every hop is pinned: the agent's metadata key, the recorder's mapping, the cache, and the JSON row, including a row written before the field existed.
/// </summary>
public sealed class ServerTrustCapabilitiesTests
{
    [Fact]
    public void Recorder_MapsTheAgentsTrustReport()
    {
        var response = new CapabilitiesResponse { Metadata = new Dictionary<string, string> { [ServerCertificateCapabilities.TrustMetadataKey] = "AA,BB" } };

        MachineCapabilitiesRecorder.Map(response).ServerTrust.ShouldBe("AA,BB");
    }

    [Fact]
    public void Recorder_AnOldAgentThatReportsNothing_MapsToEmpty()
    {
        MachineCapabilitiesRecorder.Map(new CapabilitiesResponse()).ServerTrust.ShouldBe(string.Empty);
    }

    [Fact]
    public void Cache_KeepsTheTrustReport_AndExposesItAsAList()
    {
        var cache = new InMemoryMachineRuntimeCapabilitiesCache();

        cache.Store(5, new Dictionary<string, string> { [ServerCertificateCapabilities.TrustMetadataKey] = "AA, BB" }, "2.0.0", new List<string> { ServerCertificateCapabilities.V1 });

        cache.TryGet(5).TrustedServerThumbprints.ShouldBe(new[] { "AA", "BB" });
        cache.TryGet(5).SupportsServerCertificateService.ShouldBeTrue();
        MachineRuntimeCapabilities.Empty.SupportsServerCertificateService.ShouldBeFalse();
    }

    [Fact]
    public void PersistedJson_CarriesTheTrustReport_UnderAPinnedName()
    {
        var json = JsonSerializer.Serialize(new MachineRuntimeCapabilitiesPersistence.PersistedCapabilities { Os = "Linux", ServerTrust = "AA,BB" }, MachineRuntimeCapabilitiesPersistence.SerializerOptions);

        json.ShouldContain("\"serverTrust\":\"AA,BB\"");
    }

    [Fact]
    public void PersistedJson_WrittenBeforeRotationExisted_StillDeserialises()
    {
        var persisted = JsonSerializer.Deserialize<MachineRuntimeCapabilitiesPersistence.PersistedCapabilities>("{\"os\":\"Linux\",\"supportedServices\":[\"IScriptService/v1\"]}", MachineRuntimeCapabilitiesPersistence.SerializerOptions);

        persisted.ShouldNotBeNull();
        persisted.ServerTrust.ShouldBeNull("a row from an older server has no report; consumers coalesce it to empty");
    }
}
