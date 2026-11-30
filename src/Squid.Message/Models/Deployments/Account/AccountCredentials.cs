using Squid.Message.Attributes;

namespace Squid.Message.Models.Deployments.Account;

public class TokenCredentials
{
    [SecretField, RequiredField] public string Token { get; set; }
}

public class UsernamePasswordCredentials
{
    [RequiredField] public string Username { get; set; }
    [SecretField, RequiredField] public string Password { get; set; }
}

public class ClientCertificateCredentials
{
    [SecretField, RequiredField] public string ClientCertificateData { get; set; }
    [SecretField, RequiredField] public string ClientCertificateKeyData { get; set; }
}

public class AwsCredentials
{
    [RequiredField] public string AccessKey { get; set; }
    [SecretField, RequiredField] public string SecretKey { get; set; }
}

public class SshKeyPairCredentials
{
    [RequiredField] public string Username { get; set; }
    [SecretField, RequiredField] public string PrivateKeyFile { get; set; }
    [SecretField] public string PrivateKeyPassphrase { get; set; }
}

public class AzureServicePrincipalCredentials
{
    public string SubscriptionNumber { get; set; }
    [RequiredField] public string ClientId { get; set; }
    [RequiredField] public string TenantId { get; set; }
    [SecretField, RequiredField] public string Key { get; set; }
}

public class AzureOidcCredentials
{
    public string SubscriptionNumber { get; set; }
    [RequiredField] public string ClientId { get; set; }
    [RequiredField] public string TenantId { get; set; }
    [SecretField] public string Jwt { get; set; }
}

public class GcpCredentials
{
    [SecretField, RequiredField] public string JsonKey { get; set; }
}

public class AwsOidcCredentials
{
    [RequiredField] public string RoleArn { get; set; }
    [SecretField, RequiredField] public string WebIdentityToken { get; set; }
}

public class AwsRoleCredentials
{
    [RequiredField] public string AccessKey { get; set; }
    [SecretField, RequiredField] public string SecretKey { get; set; }
    [RequiredField] public string RoleArn { get; set; }
    public string SessionDuration { get; set; }
    [SecretField] public string ExternalId { get; set; }
}

public class OpenClawGatewayCredentials
{
    [SecretField, RequiredField] public string GatewayToken { get; set; }
    [SecretField] public string HooksToken { get; set; }
}
