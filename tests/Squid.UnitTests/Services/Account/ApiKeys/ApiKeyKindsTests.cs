using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Machines;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyKindsTests
{
    public const string MigrationScript = "20261129_add_user_account_api_key_hash_and_expiry.sql";

    [Theory]
    [InlineData(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription, ApiKeyKind.Bootstrap)]
    [InlineData(CurrentUsers.InternalUser.Id, MachineScriptService.KubernetesAgentBootstrapKeyDescription, ApiKeyKind.Bootstrap)]
    [InlineData(CurrentUsers.InternalUser.Id, "something else", ApiKeyKind.User)]
    [InlineData(CurrentUsers.InternalUser.Id, null, ApiKeyKind.User)]
    [InlineData(1, MachineScriptService.TentacleBootstrapKeyDescription, ApiKeyKind.User)]
    public void Resolve_OnlyTheInternalUsersBootstrapDescriptionsAreBootstrap(int userId, string description, ApiKeyKind expected)
    {
        ApiKeyKinds.Resolve(userId, description).ShouldBe(expected);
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
