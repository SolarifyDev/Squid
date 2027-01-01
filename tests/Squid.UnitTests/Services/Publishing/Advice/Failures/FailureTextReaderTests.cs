using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Advice.Failures;
using Squid.Message.Models.Publishing;
using Squid.Core.Services.Security;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Publishing.Advice.Failures;

/// <summary>What the text says of the app's port and page, which are the only values it names.</summary>
public class FailureTextReaderTests
{
    private const string Encrypted = "SQUID_ENCRYPTED_V2:abc";

    private static VariableDto Input(string name, string value, bool isSensitive = false) => new() { Name = PlanInputVariables.Name(name), Value = value, IsSensitive = isSensitive };

    // What is encrypted opens as "hunter".
    private static async Task<string> ReadAsync(params VariableDto[] used)
    {
        var encryption = new Mock<IVariableEncryptionService>();
        encryption.Setup(e => e.DecryptSensitiveVariablesAsync(It.IsAny<List<Variable>>(), It.IsAny<CancellationToken>())).ReturnsAsync((List<Variable> rows, CancellationToken _) => rows.Select(r => new Variable { Name = r.Name, Value = r.IsSensitive ? "hunter" : r.Value, IsSensitive = r.IsSensitive }).ToList());

        return (await new FailureTextReader(new Stored(used), encryption.Object, new PackageAdviceSetting(), new PackageReadingSetting()).ReadAsync(new FailedPublish(new Project(), 1, 1, 1, "unknown", null, null, new BuiltInPackage()), CancellationToken.None)).Text;
    }

    [Fact]
    public async Task ThePortAndThePage_AreSaid()
    {
        var text = await ReadAsync(Input(PlanInputNames.ContainerPort, "8080"), Input(PlanInputNames.HealthPath, "/up"));

        text.ShouldContain("Port of the app: 8080\n");
        text.ShouldContain("Page that is checked: \"/up\"\n");
    }

    [Fact]
    public async Task OnesMarkedAsSensitive_AreNotSaid_NorTheirEncryptedValue()
    {
        var text = await ReadAsync(Input(PlanInputNames.ContainerPort, Encrypted, true), Input(PlanInputNames.HealthPath, Encrypted, true));

        text.ShouldContain("Port of the app: not set\n");
        text.ShouldContain("Page that is checked: not set\n");
        text.ShouldNotContain("SQUID_ENCRYPTED");
        text.ShouldNotContain("hunter");
    }

    [Fact]
    public async Task ASecretInOneOfThem_IsTakenOut()
    {
        var text = await ReadAsync(new VariableDto { Name = "ADMIN", Value = Encrypted, IsSensitive = true }, Input(PlanInputNames.ContainerPort, "hunter"), Input(PlanInputNames.HealthPath, "/hunter"));

        text.ShouldContain("Port of the app: [hidden]\n");
        text.ShouldNotContain("hunter");
    }

    private sealed class Stored(IEnumerable<VariableDto> used) : IFailedPublishDataProvider
    {
        public Task<FailedPublish> FindAsync(int spaceId, int projectId, int taskId, CancellationToken ct) => Task.FromResult<FailedPublish>(null);

        public Task<List<string>> GetOutputAsync(FailedPublish failed, int maxLines, CancellationToken ct) => Task.FromResult(new List<string> { "it stopped" });

        public Task<List<VariableDto>> GetUsedVariablesAsync(FailedPublish failed, CancellationToken ct) => Task.FromResult(used.ToList());

        public Task<List<Variable>> GetVariablesNowAsync(FailedPublish failed, CancellationToken ct) => Task.FromResult(new List<Variable>());
    }
}
