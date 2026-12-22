using Squid.Message.Attributes;

namespace Squid.Message.Models.Deployments.Account;

// The credentials of each account type. Their attributes are the account type catalog (GET api/v2/resource-types/accounts): only the fields
// marked [SecretField] are secrets; ids, user names and regions are plain.

[FieldHelp("A bearer token, for a Kubernetes cluster or any API that takes one.")]
public class TokenCredentials
{
    [SecretField, RequiredField, FieldHelp("The token.")] public string Token { get; set; }
}

[FieldHelp("A user name and password.")]
public class UsernamePasswordCredentials
{
    [RequiredField, FieldHelp("The user name.", Example = "deploy")] public string Username { get; set; }
    [SecretField, RequiredField, FieldHelp("The password.")] public string Password { get; set; }
}

[FieldHelp("A client certificate and its private key, for a Kubernetes cluster.")]
public class ClientCertificateCredentials
{
    [SecretField, RequiredField, FieldHelp("The client certificate, PEM or base64.")] public string ClientCertificateData { get; set; }
    [SecretField, RequiredField, FieldHelp("The certificate's private key, PEM or base64.")] public string ClientCertificateKeyData { get; set; }
}

[FieldHelp("An AWS IAM user's access key.")]
public class AwsCredentials
{
    [RequiredField, TrimmedField, FieldHelp("The access key ID.", Example = "AKIAIOSFODNN7EXAMPLE")] public string AccessKey { get; set; }
    [SecretField, RequiredField, TrimmedField, FieldHelp("The secret access key.")] public string SecretKey { get; set; }
}

[FieldHelp("A user name and SSH private key.")]
public class SshKeyPairCredentials
{
    [RequiredField, FieldHelp("The user to sign in as.", Example = "deploy")] public string Username { get; set; }
    [SecretField, RequiredField, FieldHelp("The private key file's contents (PEM or OpenSSH).")] public string PrivateKeyFile { get; set; }
    [SecretField, FieldHelp("The private key's passphrase, when it has one.")] public string PrivateKeyPassphrase { get; set; }
}

[FieldHelp("An Azure service principal signed in with a client secret.")]
public class AzureServicePrincipalCredentials
{
    [TrimmedField, FieldHelp("The Azure subscription ID.", Example = "00000000-0000-0000-0000-000000000001")] public string SubscriptionNumber { get; set; }
    [RequiredField, TrimmedField, FieldHelp("The application (client) ID.", Example = "00000000-0000-0000-0000-000000000002")] public string ClientId { get; set; }
    [RequiredField, TrimmedField, FieldHelp("The directory (tenant) ID.", Example = "00000000-0000-0000-0000-000000000003")] public string TenantId { get; set; }
    [SecretField, RequiredField, FieldHelp("The client secret.")] public string Key { get; set; }
}

[FieldHelp("An Azure service principal signed in with OpenID Connect (a federated token).")]
public class AzureOidcCredentials
{
    [TrimmedField, FieldHelp("The Azure subscription ID.", Example = "00000000-0000-0000-0000-000000000001")] public string SubscriptionNumber { get; set; }
    [RequiredField, TrimmedField, FieldHelp("The application (client) ID.", Example = "00000000-0000-0000-0000-000000000002")] public string ClientId { get; set; }
    [RequiredField, TrimmedField, FieldHelp("The directory (tenant) ID.", Example = "00000000-0000-0000-0000-000000000003")] public string TenantId { get; set; }
    [SecretField, FieldHelp("The federated token (JWT), when it is not issued at deploy time.")] public string Jwt { get; set; }
}

[FieldHelp("A Google Cloud service account key.")]
public class GcpCredentials
{
    [SecretField, RequiredField, FieldHelp("The service account's JSON key file contents.")] public string JsonKey { get; set; }
}

[FieldHelp("An AWS role assumed with OpenID Connect (a web identity token).")]
public class AwsOidcCredentials
{
    [RequiredField, TrimmedField, FieldHelp("The ARN of the role to assume.", Example = "arn:aws:iam::123456789012:role/deploy")] public string RoleArn { get; set; }
    [SecretField, RequiredField, FieldHelp("The web identity token.")] public string WebIdentityToken { get; set; }
}

[FieldHelp("An AWS role assumed with an IAM user's access key.")]
public class AwsRoleCredentials
{
    [RequiredField, TrimmedField, FieldHelp("The access key ID.", Example = "AKIAIOSFODNN7EXAMPLE")] public string AccessKey { get; set; }
    [SecretField, RequiredField, TrimmedField, FieldHelp("The secret access key.")] public string SecretKey { get; set; }
    [RequiredField, TrimmedField, FieldHelp("The ARN of the role to assume.", Example = "arn:aws:iam::123456789012:role/deploy")] public string RoleArn { get; set; }
    [TrimmedField, FieldHelp("How long the role's session lasts, in seconds.", Example = "3600")] public string SessionDuration { get; set; }
    [SecretField, TrimmedField, FieldHelp("The external ID the role's trust policy asks for, when it asks for one.")] public string ExternalId { get; set; }
}

[FieldHelp("An OpenClaw gateway's tokens.")]
public class OpenClawGatewayCredentials
{
    [SecretField, RequiredField, FieldHelp("The gateway token.")] public string GatewayToken { get; set; }
    [SecretField, FieldHelp("The hooks token, when the gateway's hooks are used.")] public string HooksToken { get; set; }
}
