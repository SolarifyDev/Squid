using System.Text.Json;
using Squid.Message.Models.Deployments.Deployment;

namespace Squid.UnitTests.Services.Deployments.Preview;

/// <summary>
/// The preview's JSON stays what it was for a request that chooses no machines and skips no action: the fields the request details added are absent when they carry nothing
/// (a pinned legacy response must stay byte-identical), under the default and the web serializer options (the plan's rich preview uses the latter).
/// </summary>
public class DeploymentPreviewJsonShapeTests
{
    private static readonly string[] Added = ["specificMachines", "excludedMachines", "isSkippedByRequest", "skippedActions", "SpecificMachines", "ExcludedMachines", "IsSkippedByRequest", "SkippedActions"];

    public static IEnumerable<object[]> Options() => [[new JsonSerializerOptions()], [new JsonSerializerOptions(JsonSerializerDefaults.Web)], [new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }]];

    [Theory]
    [MemberData(nameof(Options))]
    public void AnEmptyRequest_AddsNoKey(JsonSerializerOptions options)
    {
        var json = JsonSerializer.Serialize(new DeploymentPreviewResult { Steps = [new DeploymentPreviewStepResult { StepName = "s", IsApplicable = true }] }, options);

        Added.ShouldAllBe(key => !json.Contains($"\"{key}\""), json);
    }

    [Theory]
    [MemberData(nameof(Options))]
    public void ARequestThatChoosesMachinesAndSkipsActions_SaysSo(JsonSerializerOptions options)
    {
        var json = JsonSerializer.Serialize(new DeploymentPreviewResult { SpecificMachines = [new() { MachineId = 3 }], ExcludedMachines = [new() { MachineId = 4 }], Steps = [new DeploymentPreviewStepResult { IsSkippedByRequest = true, SkippedActions = [new() { ActionId = 5, ActionName = "a" }] }] }, options);

        var lower = json.ToLowerInvariant();

        new[] { "specificmachines", "excludedmachines", "isskippedbyrequest", "skippedactions" }.ShouldAllBe(key => lower.Contains($"\"{key}\""), json);
    }
}
