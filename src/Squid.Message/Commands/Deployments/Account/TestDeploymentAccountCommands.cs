using System.Text.Json;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Account;

/// <summary>Tests credentials that are not saved yet: the same fields as creating an account.</summary>
[RequiresPermission(Permission.AccountCreate)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
[MessageSummary("Test unsaved deployment account credentials.")]
[ChangeRisk(ChangeRisk.High)]
public class TestDeploymentAccountCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    [ResourceTypeDiscriminator(ResourceTypeKinds.Accounts)] public AccountType AccountType { get; set; }
    [SecretField, ShapedByResourceType] public JsonElement? Credentials { get; set; }
}

/// <summary>
/// Tests a saved account. Optional edits (the same fields as updating it) are applied first without saving, so an edit
/// form can test its changes; secrets the edit leaves out are taken from the saved account.
/// </summary>
[RequiresPermission(Permission.AccountEdit)]
[MessageSummary("Test a saved deployment account, optionally with unsaved edits.")]
[ChangeRisk(ChangeRisk.High)]
public class TestSavedDeploymentAccountCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    [ResourceScope(ResourceKind.DeploymentAccount)]
    public int AccountId { get; set; }
    [ResourceTypeDiscriminator(ResourceTypeKinds.Accounts, Edit = true)] public AccountType AccountType { get; set; }
    [SecretField, ShapedByResourceType] public JsonElement? Credentials { get; set; }
    public List<string> ClearCredentialFields { get; set; }
}

/// <summary>Runs the connection check of every target that logs in with the account (each one recorded like its manual health check).</summary>
[RequiresPermission(Permission.AccountView)]
[RequiresPermission(Permission.MachineEdit)]
[MessageSummary("Run a connection check on every target that uses a deployment account.")]
[ChangeRisk(ChangeRisk.High)]
public class TestDeploymentAccountTargetsCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    [ResourceScope(ResourceKind.DeploymentAccount)]
    public int AccountId { get; set; }
}

public class TestDeploymentAccountResponse : SquidResponse<ConnectionTestResult>
{
}

// One response type per command, each the shared envelope with no members of its own: the JSON is the same, and every action's 200 type
// names the one message that produces it.
public class TestUnsavedDeploymentAccountResponse : TestDeploymentAccountResponse
{
}

public class TestSavedDeploymentAccountResponse : TestDeploymentAccountResponse
{
}

public class TestDeploymentAccountTargetsResponse : SquidResponse<List<TargetConnectionTestResult>>
{
}
