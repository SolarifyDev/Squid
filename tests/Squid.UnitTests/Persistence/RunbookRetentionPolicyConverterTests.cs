using System.Text.Json;
using Squid.Core.Persistence.EntityConfigurations;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.UnitTests.Persistence;

public class RunbookRetentionPolicyConverterTests
{
    [Theory]
    [InlineData(0, RunbookRunRetentionMode.Default, null)]
    [InlineData(1, RunbookRunRetentionMode.Forever, null)]
    [InlineData(2, RunbookRunRetentionMode.Runs, 20)]
    [InlineData(3, RunbookRunRetentionMode.Days, 14)]
    public void StoredPolicies_KeepTheirNumericMode(int storedMode, RunbookRunRetentionMode mode, int? quantity)
    {
        var converter = new RunbookRetentionPolicyConverter();
        var existing = JsonSerializer.Serialize(new { Mode = storedMode, Quantity = quantity });
        var policy = new RunbookRunRetentionPolicy(mode, quantity);

        converter.ConvertFromProvider(existing).ShouldBe(policy);
        using var written = JsonDocument.Parse((string)converter.ConvertToProvider(policy));
        written.RootElement.GetProperty("Mode").GetInt32().ShouldBe(storedMode);
        written.RootElement.GetProperty("Quantity").Deserialize<int?>().ShouldBe(quantity);
    }
}
