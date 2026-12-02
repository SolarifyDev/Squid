using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;

/// <summary>
/// The settings of an EKS credential: <c>--cluster-name</c>, <c>--region</c> and a role chain, one <c>--assume-role-arn</c>
/// per role in the order they are assumed, each optionally followed by its <c>--assume-role-duration-seconds</c> and
/// <c>--assume-role-external-id-env</c>. Squid keeps an external id secret, so the argument names the environment variable
/// that holds it, never the value.
/// </summary>
public sealed record AwsEksOptions(string ClusterName, string Region, IReadOnlyList<AwsAssumeRoleRequest> RoleChain)
{
    public const string ClusterNameOption = "--cluster-name";
    public const string RegionOption = "--region";
    public const string RoleArnOption = "--assume-role-arn";
    public const string ExternalIdEnvOption = "--assume-role-external-id-env";
    public const string DurationOption = "--assume-role-duration-seconds";

    // The session name the kubectl-context script has always given `aws sts assume-role`.
    public const string SessionName = "squid-deploy";

    public static AwsEksOptions Parse(KubeCredentialRequest request)
    {
        var clusterName = Required(request, ClusterNameOption);
        var region = Required(request, RegionOption);

        if (!AwsEndpoints.IsSupported(region))
            throw new KubeCredentialException($"AWS region '{region}' is not in a partition squid-calamari signs for (aws, aws-cn, aws-us-gov); use the AWS CLI (aws eks get-token) for it.");

        return new AwsEksOptions(clusterName, region, ParseRoleChain(request));
    }

    private static List<AwsAssumeRoleRequest> ParseRoleChain(KubeCredentialRequest request)
    {
        var chain = new List<AwsAssumeRoleRequest>();

        foreach (var (name, value) in request.Options)
        {
            if (name == RoleArnOption) chain.Add(new AwsAssumeRoleRequest(value, SessionName));
            else if (name == ExternalIdEnvOption) chain[LastRole(chain, name)] = chain[^1] with { ExternalId = ExternalIdFrom(request, value) };
            else if (name == DurationOption) chain[LastRole(chain, name)] = chain[^1] with { DurationSeconds = ParseDuration(value) };
        }

        return chain;
    }

    private static string ExternalIdFrom(KubeCredentialRequest request, string variable) => request.Env(variable) ?? throw new KubeCredentialException($"{ExternalIdEnvOption} names {variable}, but that environment variable is empty.");

    private static int LastRole(List<AwsAssumeRoleRequest> chain, string option) => chain.Count > 0 ? chain.Count - 1 : throw new KubeCredentialException($"{option} must follow the {RoleArnOption} it applies to.");

    private static int? ParseDuration(string value)
    {
        if (string.IsNullOrEmpty(value)) return null;

        return int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? seconds : throw new KubeCredentialException($"{DurationOption} must be a whole number of seconds, not '{value}'.");
    }

    private static string Required(KubeCredentialRequest request, string option) => NullIfEmpty(request.Option(option)) ?? throw new KubeCredentialException($"{option} is required.");

    private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
