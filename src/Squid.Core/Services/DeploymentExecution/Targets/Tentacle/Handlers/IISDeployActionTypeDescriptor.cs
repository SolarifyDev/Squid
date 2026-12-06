using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.Tentacle.Handlers;

/// <summary>
/// Spec of <see cref="IISDeployActionHandler"/>. Every key is one of <see cref="IISDeployScriptBuilder.RecognisedProperties"/>; defaults and
/// accepted values are the embedded PowerShell script's. With no CreateOrUpdate toggle set to True the script skips the deployment.
/// </summary>
public sealed class IISDeployActionTypeDescriptor : IActionTypeDescriptor
{
    internal const string SpecificUser = "SpecificUser";

    /// <summary>
    /// What the embedded script reads of each binding (<c>$binding.&lt;key&gt;</c>, PowerShell: keys match without regard to case). enabled and
    /// requireSni go through <c>[Bool]::Parse</c>, so they take true/false or "True"/"False"; a binding without enabled fails the deployment, and
    /// so does an enabled one without requireSni (a disabled binding is skipped before requireSni is read).
    /// </summary>
    internal static readonly PropertySchema BindingsSchema = PropertySchemas.ArrayOf(PropertySchemas.Obj(
            ("protocol", PropertySchemas.Str("http (default), https, net.tcp, net.pipe, net.msmq or msmq.formatname.")),
            ("ipAddress", PropertySchemas.Str("An IP address, or * (default) for all.")),
            ("port", PropertySchemas.StrOrInt("The port.")),
            ("host", PropertySchemas.Str("The host name; empty for any.")),
            ("thumbprint", PropertySchemas.Str("For https: the thumbprint of a certificate in LocalMachine on the target.")),
            ("certificateVariable", PropertySchemas.Str("For https: the name of a certificate variable; wins over thumbprint.")),
            ("requireSni", BooleanLike),
            ("enabled", BooleanLike.Describe("False skips the binding.")))
        .IgnoringCase().Require("enabled") with { AnyOf = [new PropertySchema { Required = ["requireSni"], CaseInsensitive = true }, PropertySchemas.Obj(("enabled", new PropertySchema { Enum = [false, "False"], CaseInsensitive = true })).Opened().IgnoringCase()] });

    private static PropertySchema BooleanLike => PropertySchemas.Any("true/false, or \"True\"/\"False\".", new PropertySchema { Type = PropertySchemas.Boolean }, PropertySchemas.OneOf(null, "True", "False").IgnoringCase());

    private static readonly PropertyAllowedValue[] IdentityTypes = [Value("ApplicationPoolIdentity"), Value("LocalService"), Value("LocalSystem"), Value("NetworkService"), Value(SpecificUser, "Specific user")];

    private const string IdentityHelp = "Choose the application pool identity (no default: unset writes an empty identity); SpecificUser needs a user and password.";

    private static readonly PropertyAllowedValue[] FrameworkVersions = [Value("v4.0"), Value("v2.0"), Value("No Managed Code")];

    private const string FrameworkHelp = "Choose the .NET CLR version; an empty value also means No Managed Code.";

    public static readonly ActionTypeSpec Definition = new()
    {
        Type = SpecialVariables.ActionTypes.DeployToIISWebSite,
        Aliases = [SpecialVariables.ActionTypeAliases.IIS],
        DisplayName = "Deploy to IIS",
        Summary = "Create or update an IIS web site, web application or virtual directory on a Windows Tentacle.",
        Category = ActionTypeCategory.Windows,
        Scope = ActionTypeScope.Target,
        TargetKinds = [ActionTargetKind.TentacleListening, ActionTargetKind.TentaclePolling],
        RunsOn = ActionRunsOn.Target,
        Package = ActionPackageModel.None,
        Properties =
        [
            BoolKey(IISDeployProperties.CreateOrUpdateWebSite, "Set True to create or update the web site."),
            BoolKey(IISDeployProperties.WebApplicationCreateOrUpdate, "Set True to create or update a web application."),
            BoolKey(IISDeployProperties.VirtualDirectoryCreateOrUpdate, "Set True to create or update a virtual directory."),

            StringKey(IISDeployProperties.WebSiteName, "Set the IIS web site name.").RequiredWhen(IISDeployProperties.CreateOrUpdateWebSite, True),
            StringKey(IISDeployProperties.ApplicationPoolName, "Set the application pool name.").RequiredWhen(IISDeployProperties.CreateOrUpdateWebSite, True),
            EnumKey(IISDeployProperties.ApplicationPoolIdentityType, IdentityHelp, null, IdentityTypes).RequiredWhen(IISDeployProperties.CreateOrUpdateWebSite, True),
            StringKey(IISDeployProperties.ApplicationPoolUsername, "Set the pool user as DOMAIN\\user or .\\user.").RequiredWhen(IISDeployProperties.ApplicationPoolIdentityType, SpecificUser),
            StringKey(IISDeployProperties.ApplicationPoolPassword, "Set the pool user's password; reference a sensitive variable.").RequiredWhen(IISDeployProperties.ApplicationPoolIdentityType, SpecificUser).AsSecret(),
            EnumKey(IISDeployProperties.ApplicationPoolFrameworkVersion, FrameworkHelp, null, FrameworkVersions).RequiredWhen(IISDeployProperties.CreateOrUpdateWebSite, True),
            JsonKey(IISDeployProperties.Bindings, "List bindings as JSON: [{protocol, ipAddress, port, host, thumbprint|certificateVariable, requireSni, enabled}]; enabled required, requireSni when enabled.").WithSchema(BindingsSchema),
            EnumKey(IISDeployProperties.ExistingBindings, "Choose Replace to drop unlisted bindings or Merge to keep them.", "Replace", Value("Replace"), Value("Merge")),
            PathKey(IISDeployProperties.WebRoot, "Set the physical path the web site serves."),
            BoolKey(IISDeployProperties.EnableAnonymousAuthentication, "Set True or False for anonymous authentication; the script always applies it.", null).RequiredWhen(IISDeployProperties.CreateOrUpdateWebSite, True),
            BoolKey(IISDeployProperties.EnableBasicAuthentication, "Set True or False for basic authentication; the script always applies it.", null).RequiredWhen(IISDeployProperties.CreateOrUpdateWebSite, True),
            BoolKey(IISDeployProperties.EnableWindowsAuthentication, "Set True or False for Windows authentication; the script always applies it.", null).RequiredWhen(IISDeployProperties.CreateOrUpdateWebSite, True),
            BoolKey(IISDeployProperties.StartApplicationPool, "Set True to start the application pool; unset leaves its state.", null),
            BoolKey(IISDeployProperties.StartWebSite, "Set True to start the web site, False to stop it; unset leaves its state.", null),
            IntKey(IISDeployProperties.MaxRetryFailures, "Set how often to retry when the IIS configuration is locked.", "5"),
            IntKey(IISDeployProperties.SleepBetweenRetryFailuresInSeconds, "Set the seconds between retries (max 60; unset waits 1-3 s at random)."),

            StringKey(IISDeployProperties.WebApplicationWebSiteName, "Set the parent web site of the web application.").RequiredWhen(IISDeployProperties.WebApplicationCreateOrUpdate, True),
            StringKey(IISDeployProperties.WebApplicationVirtualPath, "Set the web application's virtual path, for example /api.").RequiredWhen(IISDeployProperties.WebApplicationCreateOrUpdate, True),
            PathKey(IISDeployProperties.WebApplicationPhysicalPath, "Set the web application's physical path."),
            StringKey(IISDeployProperties.WebApplicationApplicationPoolName, "Set the web application's application pool.").RequiredWhen(IISDeployProperties.WebApplicationCreateOrUpdate, True),
            EnumKey(IISDeployProperties.WebApplicationApplicationPoolIdentityType, IdentityHelp, null, IdentityTypes).RequiredWhen(IISDeployProperties.WebApplicationCreateOrUpdate, True),
            StringKey(IISDeployProperties.WebApplicationApplicationPoolUsername, "Set the pool user as DOMAIN\\user or .\\user.").RequiredWhen(IISDeployProperties.WebApplicationApplicationPoolIdentityType, SpecificUser),
            StringKey(IISDeployProperties.WebApplicationApplicationPoolPassword, "Set the pool user's password; reference a sensitive variable.").RequiredWhen(IISDeployProperties.WebApplicationApplicationPoolIdentityType, SpecificUser).AsSecret(),
            EnumKey(IISDeployProperties.WebApplicationApplicationPoolFrameworkVersion, FrameworkHelp, null, FrameworkVersions).RequiredWhen(IISDeployProperties.WebApplicationCreateOrUpdate, True),

            StringKey(IISDeployProperties.VirtualDirectoryWebSiteName, "Set the parent web site of the virtual directory.").RequiredWhen(IISDeployProperties.VirtualDirectoryCreateOrUpdate, True),
            StringKey(IISDeployProperties.VirtualDirectoryVirtualPath, "Set the virtual directory's path, for example /docs.").RequiredWhen(IISDeployProperties.VirtualDirectoryCreateOrUpdate, True),
            PathKey(IISDeployProperties.VirtualDirectoryPhysicalPath, "Set the virtual directory's physical path."),

            ScriptKey(IISDeployProperties.CustomScriptsPreDeploy, "Enter PowerShell to run before IIS is configured."),
            ScriptKey(IISDeployProperties.CustomScriptsPostDeploy, "Enter PowerShell to run after IIS is configured."),

            BoolKey(IISDeployProperties.ConfigurationVariablesEnabled, "Set True to replace .config appSettings and connectionStrings from variables."),
            BoolKey(IISDeployProperties.ConfigurationTransformsEnabled, "Set True to run *.Release.config and *.<Environment>.config transforms."),
            StringKey(IISDeployProperties.ConfigurationTransformsEnvironmentName, "Set the environment name used to pick *.<Environment>.config transforms."),
            TextKey(IISDeployProperties.ConfigurationTransformsAdditional, "List extra 'transform.config => target.config' pairs, one per line."),
            BoolKey(IISDeployProperties.SubstituteInFilesEnabled, "Set True to replace #{Variable} tokens in TargetFiles."),
            TextKey(IISDeployProperties.SubstituteInFilesTargetFiles, "List the files (one glob per line, relative to WebRoot) to substitute."),
            BoolKey(IISDeployProperties.StructuredConfigurationVariablesEnabled, "Set True to replace JSON leaf values from variables in Targets."),
            TextKey(IISDeployProperties.StructuredConfigurationVariablesTargets, "List the JSON files (one glob per line, relative to WebRoot) to update."),
            TextKey(IISDeployProperties.AdditionalPaths, "List extra directories (one per line) the config features also scan."),
            BoolKey(IISDeployProperties.IgnoreVariableReplacementErrors, "Set True to skip .config files that fail to parse instead of failing."),
            BoolKey(IISDeployProperties.ShouldFailDeploymentOnSubstitutionFails, "Set True to fail when a #{Variable} token has no matching variable."),
            BoolKey(IISDeployProperties.EnableDiagnosticsConfigTransformationLogging, "Set True to log each transform rule."),

            PathKey(IISDeployProperties.PackageSourcePath, "Set the path of a .zip or .nupkg already on the target to extract."),
            PathKey(IISDeployProperties.PackageExtractTo, "Set where to extract the package; unset uses WebRoot."),
            BoolKey(IISDeployProperties.PackagePurgeBeforeExtract, "Set True to empty the extract directory first."),
            BoolKey(IISDeployProperties.PackageSkipIfAlreadyInstalled, "Set True to skip when the same package was already deployed to this site."),

            TextKey(IISDeployProperties.CertificatePfxBase64, "Set a base64 PFX to import; reference a sensitive variable.").AsSecret(),
            StringKey(IISDeployProperties.CertificatePfxPassword, "Set the PFX password; reference a sensitive variable.").AsSecret(),
            StringKey(IISDeployProperties.CertificateThumbprintVariableName, "Name the variable that receives the imported thumbprint (<name>.Thumbprint).")
        ],
        Example = new Dictionary<string, string>
        {
            [IISDeployProperties.CreateOrUpdateWebSite] = True,
            [IISDeployProperties.WebSiteName] = "OrderApi",
            [IISDeployProperties.ApplicationPoolName] = "OrderApi",
            [IISDeployProperties.ApplicationPoolIdentityType] = "ApplicationPoolIdentity",
            [IISDeployProperties.ApplicationPoolFrameworkVersion] = "No Managed Code",
            [IISDeployProperties.EnableAnonymousAuthentication] = True,
            [IISDeployProperties.EnableBasicAuthentication] = False,
            [IISDeployProperties.EnableWindowsAuthentication] = False,
            [IISDeployProperties.WebRoot] = "C:\\inetpub\\OrderApi",
            [IISDeployProperties.Bindings] = "[{\"protocol\":\"http\",\"port\":\"80\",\"host\":\"\",\"requireSni\":false,\"enabled\":true}]"
        },
        Status = ActionTypeStatus.Supported
    };

    public ActionTypeSpec Spec => Definition;
}
