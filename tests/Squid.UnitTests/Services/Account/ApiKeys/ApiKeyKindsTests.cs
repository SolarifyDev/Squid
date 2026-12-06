using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Machines;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyKindsTests
{
    public const string MigrationScript = "20261129_add_user_account_api_key_hash_and_expiry.sql";

    [Theory]
    [InlineData(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription, ApiKeyKind.User, ApiKeyKind.Bootstrap)]
    [InlineData(CurrentUsers.InternalUser.Id, MachineScriptService.KubernetesAgentBootstrapKeyDescription, ApiKeyKind.User, ApiKeyKind.Bootstrap)]
    [InlineData(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription, ApiKeyKind.AiAgent, ApiKeyKind.Bootstrap)]
    [InlineData(CurrentUsers.InternalUser.Id, "something else", ApiKeyKind.User, ApiKeyKind.User)]
    [InlineData(CurrentUsers.InternalUser.Id, null, ApiKeyKind.User, ApiKeyKind.User)]
    [InlineData(1, MachineScriptService.TentacleBootstrapKeyDescription, ApiKeyKind.User, ApiKeyKind.User)]
    [InlineData(1, "agent", ApiKeyKind.AiAgent, ApiKeyKind.AiAgent)]
    public void Resolve_OnlyTheInternalUsersBootstrapDescriptionsAreBootstrap_OtherwiseTheRequestedKind(int userId, string description, ApiKeyKind requested, ApiKeyKind expected)
    {
        ApiKeyKinds.Resolve(userId, description, requested).ShouldBe(expected);
    }

    [Theory]
    [InlineData(ApiKeyKind.User, 1)]
    [InlineData(ApiKeyKind.Bootstrap, 2)]
    [InlineData(ApiKeyKind.AiAgent, 3)]
    public void Kind_PersistedValues_ArePinned(ApiKeyKind kind, short stored)
    {
        ((short)kind).ShouldBe(stored, "user_account_api_key.kind stores these values; renumbering reclassifies every existing key");
    }

    [Fact]
    public void Kind_IsOnlyEverChosenWhenAKeyIsCreated()
    {
        // A kind that can be changed later lets an AI-agent key be turned into an ordinary one; no command but the create may carry it.
        var carriers = typeof(CreateUserApiKeyCommand).Assembly.GetTypes().Where(t => typeof(Mediator.Net.Contracts.ICommand).IsAssignableFrom(t) && t.GetProperties().Any(p => (Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType) == typeof(ApiKeyKind))).Select(t => t.Name);

        carriers.ShouldBe([nameof(CreateUserApiKeyCommand)]);
    }

    [Fact]
    public void MigrationSql_ClassifiesBootstrapKeysWithTheSameLiteralsAsTheCode()
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript));

        var userId = Regex.Match(sql, @"NEW\.user_account_id\s*=\s*(\d+)").Groups[1].Value;
        var list = Regex.Match(sql, @"NEW\.description\s+IN\s*\((?<list>.*?)\)\s*THEN", RegexOptions.Singleline).Groups["list"].Value;
        var descriptions = Regex.Matches(list, "'((?:[^']|'')*)'").Select(m => m.Groups[1].Value.Replace("''", "'")).ToArray();

        userId.ShouldBe(CurrentUsers.InternalUser.Id.ToString(), "the migration must classify the same owner as ApiKeyKinds.Resolve");
        descriptions.ShouldBe(ApiKeyKinds.BootstrapDescriptions, ignoreOrder: true, customMessage: "the migration's bootstrap descriptions drifted from the C# constants");
    }
}
