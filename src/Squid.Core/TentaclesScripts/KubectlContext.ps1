$ErrorActionPreference = "Stop"
function B64D($s) { if ([string]::IsNullOrEmpty($s)) { return "" }; [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($s)) }

# --- Configure kubectl context ---
$kubeconfigPath = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "kubectl-config-$([Guid]::NewGuid().ToString('N')).yaml")
$env:KUBECONFIG = $kubeconfigPath

$kubectlExe = B64D "{{KubectlExe}}"
if ([string]::IsNullOrEmpty($kubectlExe)) {
    $kubectlExe = "kubectl"
}

try {
    $certPath = $null
    $clientCertPath = $null
    $clientKeyPath = $null
    $gkeKeyFile = $null
    $gcloudConfigDir = $null
    $awsWebIdentityFile = $null
    $script:kubeCredentialFile = $null
    $credFile = $null

    $TARGET_NAME = B64D "{{TargetName}}"
    $AUTH_IDENTITY = B64D "{{AuthIdentity}}"
    $clusterUrl = B64D "{{ClusterUrl}}"
    $ACCOUNT_TYPE = B64D "{{AccountType}}"
    $skipTls = B64D "{{SkipTlsVerification}}"
    $namespace = B64D "{{Namespace}}"
    $clusterName = "squid-cluster"
    $contextName = "squid-context"
    $userName = "squid-user"

    # Every connection failure names the target and the field to fix; secrets are never printed.
    # The messages are kept byte-identical with KubectlContext.sh.
    function Fail-Connect([string]$Message) {
        [Console]::Error.WriteLine("ERROR: Cannot connect to Kubernetes target '$TARGET_NAME': $Message")
        exit 1
    }

    # A file that will hold a secret is created empty and made owner-only before the secret is written, like everything KubectlContext.sh
    # writes under its umask 077: otherwise it lands in the shared temp directory readable by every local user (0644 under the default umask).
    function Write-OwnerOnlyFile([string]$Path, [string]$Content) {
        [System.IO.File]::WriteAllText($Path, "")
        if (-not $IsWindows) { & chmod 600 $Path }
        [System.IO.File]::WriteAllText($Path, $Content)
    }

    function Require-Input([string]$Value, [string]$Message) {
        if ([string]::IsNullOrEmpty($Value)) { Fail-Connect $Message }
    }

    Write-Host "Connecting to Kubernetes target '$TARGET_NAME'"
    Write-Host "  Cluster URL: $(if ($clusterUrl) { $clusterUrl } else { '(provided by the cloud provider)' })"
    Write-Host "  Auth method: $ACCOUNT_TYPE"
    Write-Host "  Credentials: $AUTH_IDENTITY"
    Write-Host "  Namespace:   $(if ($namespace) { $namespace } else { 'default' })"

    # AKS and GKE: the cloud CLI writes the cluster, its credentials and a context into the kubeconfig.
    $cloudKubeconfig = @("AzureServicePrincipal", "AzureOidc", "GoogleCloudAccount") -contains $ACCOUNT_TYPE
    if (-not $cloudKubeconfig) {
        Require-Input $clusterUrl "the Cluster URL is empty. Edit the target and enter the Kubernetes API server URL, for example https://my-cluster.example.com:6443."
    }

    $clusterCertificate = B64D "{{ClusterCertificate}}"

    # Set cluster
    if (-not $cloudKubeconfig) {
        $clusterArgs = @("config", "set-cluster", $clusterName, "--server=$clusterUrl")

        if ($skipTls -eq "True") {
            $clusterArgs += "--insecure-skip-tls-verify=true"
        }

        if ($clusterCertificate -ne "") {
            $certPath = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "ca-cert-$([Guid]::NewGuid().ToString('N')).pem")
            [System.IO.File]::WriteAllText($certPath, $clusterCertificate)
            $clusterArgs += "--certificate-authority=$certPath"
        }

        & $kubectlExe @clusterArgs
        if ($LASTEXITCODE -ne 0) { throw "kubectl config set-cluster failed" }
    }

    function Require-AwsCluster {
        $script:AWS_CLUSTER_NAME = B64D "{{AwsClusterName}}"
        $script:AWS_REGION = B64D "{{AwsRegion}}"
        $awsRegionNote = B64D "{{AwsRegionNote}}"
        Require-Input $AWS_CLUSTER_NAME "the EKS cluster name is empty. Edit the target and enter the EKS cluster name exactly as 'aws eks list-clusters' shows it."
        Require-Input $AWS_REGION "the AWS region is empty and the Cluster URL is not an EKS endpoint it can be read from. Edit the target and enter the region the EKS cluster runs in, for example us-east-1."
        Write-Host "  EKS cluster: $AWS_CLUSTER_NAME (region $AWS_REGION)"
        if ($awsRegionNote) { Write-Host "  $awsRegionNote" }
    }

    function Require-AwsStaticKeys {
        $accessKey = B64D "{{AccessKey}}"
        Require-Input $accessKey "the Access Key ID of $AUTH_IDENTITY is empty. Edit the AWS account and enter the access key ID."
        # A temporary key is valid only with its session token, which an AWS account does not store (AwsKeyVerdicts).
        if ($accessKey -clike "ASIA*") { $AWS_KEY_SUFFIX = $accessKey.Substring($accessKey.Length - 4); Fail-Connect "the Access Key ID of $AUTH_IDENTITY is a temporary key (ASIA, ****$AWS_KEY_SUFFIX), which AWS accepts only with the session token issued with it, and Squid stores no session token. Use a long-term access key (AKIA) of an IAM user, or an AWS role or OIDC account for temporary credentials." }
        $script:credFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "cred-aws-$([Guid]::NewGuid().ToString('N'))")
        Write-OwnerOnlyFile $script:credFile (B64D "{{SecretKey}}")
        $secretKey = [System.IO.File]::ReadAllText($script:credFile).Trim()
        Require-Input $secretKey "the Secret Access Key of $AUTH_IDENTITY is empty. Edit the AWS account and enter the secret access key."
        $suffix = if ($accessKey.Length -ge 4) { $accessKey.Substring($accessKey.Length - 4) } else { "" }
        Write-Host "  Access key:  ****$suffix"
        # Static keys must be used alone: an ambient session token or profile would be mixed into the signature.
        Remove-Item Env:AWS_SESSION_TOKEN, Env:AWS_PROFILE, Env:AWS_DEFAULT_PROFILE -ErrorAction SilentlyContinue
        $env:AWS_ACCESS_KEY_ID = $accessKey
        $env:AWS_SECRET_ACCESS_KEY = $secretKey
    }

    function Require-AzureLogin {
        if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
            Fail-Connect "the Azure CLI (az) is not installed on the Squid server, and $AUTH_IDENTITY needs it to sign in to Azure. Install the Azure CLI on the server."
        }
        Require-AzureInputs
    }

    function Require-AzureInputs {
        $script:AZURE_CLIENT_ID = B64D "{{AzureClientId}}"
        $script:AZURE_TENANT_ID = B64D "{{AzureTenantId}}"
        $script:AZURE_SUBSCRIPTION_ID = B64D "{{AzureSubscriptionId}}"
        $script:AKS_CLUSTER_NAME = B64D "{{AksClusterName}}"
        $script:AKS_RESOURCE_GROUP = B64D "{{AksClusterResourceGroup}}"
        Require-Input $AZURE_CLIENT_ID "the Client (application) ID of $AUTH_IDENTITY is empty. Edit the Azure account and enter the application ID."
        Require-Input $AZURE_TENANT_ID "the Tenant ID of $AUTH_IDENTITY is empty. Edit the Azure account and enter the tenant (directory) ID."
        Require-Input $AZURE_SUBSCRIPTION_ID "the Subscription ID of $AUTH_IDENTITY is empty. Edit the Azure account and enter the subscription ID."
        Require-Input $AKS_CLUSTER_NAME "the AKS cluster name is empty. Edit the target and enter the AKS cluster name."
        Require-Input $AKS_RESOURCE_GROUP "the AKS resource group is empty. Edit the target and enter the resource group of the AKS cluster."
    }

    function Get-AksCredentials {
        & az account set --subscription $AZURE_SUBSCRIPTION_ID
        if ($LASTEXITCODE -ne 0) { throw "az account set failed" }
        $aksArgs = @("aks", "get-credentials", "--resource-group", $AKS_RESOURCE_GROUP, "--name", $AKS_CLUSTER_NAME, "--file", $kubeconfigPath, "--overwrite-existing")
        if ((B64D "{{AksUseAdminCredentials}}") -eq "True") { $aksArgs += "--admin" }
        & az @aksArgs
        if ($LASTEXITCODE -ne 0) { throw "az aks get-credentials failed" }
        # Microsoft Entra ID clusters get a kubeconfig that signs in through kubelogin; point it at the az login above.
        if (Select-String -Path $kubeconfigPath -Pattern "kubelogin|auth-provider" -Quiet) {
            if (-not (Get-Command kubelogin -ErrorAction SilentlyContinue)) {
                Fail-Connect "AKS cluster '$AKS_CLUSTER_NAME' signs in with Microsoft Entra ID, which needs kubelogin, but kubelogin is not installed on the Squid server. Install kubelogin on the server, or enable 'Use admin credentials' on the target if the cluster allows local accounts."
            }
            & kubelogin convert-kubeconfig -l azurecli --kubeconfig $kubeconfigPath
            if ($LASTEXITCODE -ne 0) {
                Fail-Connect "kubelogin could not switch the AKS kubeconfig to Azure CLI sign-in (kubelogin convert-kubeconfig -l azurecli failed)."
            }
        }
    }

    # AKS without the Azure CLI or kubelogin, the same as KubectlContext.sh: squid-calamari signs the account in to
    # Microsoft Entra ID, fetches the cluster's kubeconfig from Azure Resource Manager and switches its Entra ID user to
    # `squid-calamari kube-credential`. The secret reaches the owner-only credential file as the base64 Squid rendered.
    # Returns $false (keep the Azure CLI, as before) without squid-calamari or for a cluster with local accounts.
    function Get-AksCredentialsNatively([string]$Login, [string]$SecretName, [string]$SecretBase64) {
        if (-not $kubeCredentialPlugin) { return $false }
        Require-AzureInputs
        if ([string]::IsNullOrEmpty($SecretBase64) -and $Login -eq "spn") { Fail-Connect "the client secret of $AUTH_IDENTITY is empty. Edit the Azure account and enter the client secret." }
        if ([string]::IsNullOrEmpty($SecretBase64)) { Fail-Connect "the federated (OIDC) token of $AUTH_IDENTITY is empty. Edit the Azure OIDC account and provide the token." }
        $script:kubeCredentialFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "kube-cred-$([Guid]::NewGuid().ToString('N'))")
        [System.IO.File]::WriteAllText($script:kubeCredentialFile, "")
        if (-not $IsWindows) { & chmod 600 $script:kubeCredentialFile }
        [System.IO.File]::WriteAllText($script:kubeCredentialFile, "$SecretName=$SecretBase64`n")
        # Decoded into variables first: an empty placeholder inside a nested "...$(B64D "")..." would not parse.
        $azureAuthorityHost = B64D "{{AzureAuthorityHost}}"
        $azureResourceManager = B64D "{{AzureResourceManager}}"
        $clusterArgs = @("kube-cluster", "--provider=azure-aks", "--authority-host=$azureAuthorityHost", "--tenant-id=$AZURE_TENANT_ID", "--client-id=$AZURE_CLIENT_ID", "--login=$Login", "--resource-manager=$azureResourceManager", "--subscription-id=$AZURE_SUBSCRIPTION_ID", "--resource-group=$AKS_RESOURCE_GROUP", "--cluster-name=$AKS_CLUSTER_NAME", "--kubeconfig=$kubeconfigPath", "--exec-command=$kubeCredentialPlugin")
        $env:SQUID_KUBE_CREDENTIAL_FILE = $script:kubeCredentialFile
        try { $signIn = & $kubeCredentialPlugin @clusterArgs; $clusterExit = $LASTEXITCODE } finally { Remove-Item Env:SQUID_KUBE_CREDENTIAL_FILE -ErrorAction SilentlyContinue }
        if ($clusterExit -ne 0) { exit 1 }
        if ("$signIn".Trim() -ne "microsoft-entra-id") {
            Write-Host "  AKS cluster '$AKS_CLUSTER_NAME' signs in with local accounts: using the Azure CLI"
            Remove-Item $script:kubeCredentialFile -Force -ErrorAction SilentlyContinue
            $script:kubeCredentialFile = $null
            return $false
        }
        Write-Host "  AKS token:   signed by Squid ($kubeCredentialPlugin kube-credential)"
        return $true
    }

    # GKE without gcloud or gke-gcloud-auth-plugin, the same as KubectlContext.sh: squid-calamari signs the service account
    # key in, describes the cluster through the Kubernetes Engine API and writes the kubeconfig with a user that runs
    # `squid-calamari kube-credential`. The key reaches the owner-only credential file as the base64 Squid rendered.
    # Returns $false (keep gcloud, as before) without squid-calamari or for a cluster reachable only through its DNS endpoint.
    function Get-GkeCredentialsNatively {
        if (-not $kubeCredentialPlugin) { return $false }
        $script:kubeCredentialFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "kube-cred-$([Guid]::NewGuid().ToString('N'))")
        [System.IO.File]::WriteAllText($script:kubeCredentialFile, "")
        if (-not $IsWindows) { & chmod 600 $script:kubeCredentialFile }
        $gcpJsonKeyBase64 = "{{GcpJsonKey}}"
        [System.IO.File]::WriteAllText($script:kubeCredentialFile, "GOOGLE_SERVICE_ACCOUNT_KEY=$gcpJsonKeyBase64`n")
        # Decoded into variables first: an empty placeholder inside a nested "...$(B64D "")..." would not parse.
        $gkeContainerApi = B64D "{{GkeContainerApi}}"
        $gkeLocation = if ($gkeRegion -ne "") { $gkeRegion } else { $gkeZone }
        $clusterArgs = @("kube-cluster", "--provider=gcp-gke", "--container-api=$gkeContainerApi", "--project=$gkeProject", "--location=$gkeLocation", "--cluster-name=$gkeCluster")
        $gkeInternal = B64D "{{GkeUseClusterInternalIp}}"
        if ($gkeInternal -eq "True") { $clusterArgs += "--internal-ip" }
        $clusterArgs += @("--kubeconfig=$kubeconfigPath", "--exec-command=$kubeCredentialPlugin")
        $env:SQUID_KUBE_CREDENTIAL_FILE = $script:kubeCredentialFile
        try { $signIn = & $kubeCredentialPlugin @clusterArgs; $clusterExit = $LASTEXITCODE } finally { Remove-Item Env:SQUID_KUBE_CREDENTIAL_FILE -ErrorAction SilentlyContinue }
        if ($clusterExit -ne 0) { exit 1 }
        if ("$signIn".Trim() -ne "google-oauth") {
            Write-Host "  GKE cluster '$gkeCluster' is reachable only through its DNS endpoint: using gcloud"
            Remove-Item $script:kubeCredentialFile -Force -ErrorAction SilentlyContinue
            $script:kubeCredentialFile = $null
            return $false
        }
        Write-Host "  GKE token:   signed by Squid ($kubeCredentialPlugin kube-credential)"
        return $true
    }

    # EKS tokens: when the server ships squid-calamari and it can sign for this account and region, kubectl runs it
    # as the credential plugin (it signs the token itself, no AWS CLI needed); otherwise `aws eks get-token`, as before.
    $kubeCredentialPlugin = B64D "{{KubeCredentialPlugin}}"
    $script:awsRoleChain = @()
    $script:awsRoleSecretVars = @()

    # Secrets never ride on a command line: the arguments of a running process are visible to every other process on
    # the host. kubectl is given a placeholder where a secret belongs and writes the kubeconfig exactly as before; the
    # secret is then written over the placeholder in the kubeconfig by this script, the same as KubectlContext.sh.
    $script:kubeconfigSecrets = @()

    # $Value as a double-quoted YAML (and JSON) scalar.
    function ConvertTo-YamlDoubleQuoted([string]$Value) {
        $quoted = New-Object System.Text.StringBuilder
        [void]$quoted.Append('"')
        foreach ($ch in $Value.ToCharArray()) {
            $code = [int]$ch
            if ($code -eq 34) { [void]$quoted.Append('\"') }
            elseif ($code -eq 92) { [void]$quoted.Append('\\') }
            elseif ($code -lt 32 -or $code -eq 127) { [void]$quoted.Append(('\u{0:X4}' -f $code)) }
            else { [void]$quoted.Append($ch) }
        }
        [void]$quoted.Append('"')
        return $quoted.ToString()
    }

    # The argument for kubectl: $FixedPart is its fixed part (--token=), $Secret the secret, which is kept for
    # Set-KubeconfigSecrets and replaced by a placeholder. An empty secret is not a secret: it stays as it was.
    function Add-KubeconfigSecret([string]$FixedPart, [string]$Secret) {
        if ([string]::IsNullOrEmpty($Secret)) { return $FixedPart }
        $script:kubeconfigSecrets += $Secret
        return $FixedPart + "__SQUID_SECRET_" + $script:kubeconfigSecrets.Count + "__"
    }

    function Set-KubeconfigSecrets {
        for ($i = 1; $i -le $script:kubeconfigSecrets.Count; $i++) {
            $placeholder = "__SQUID_SECRET_" + $i + "__"
            $content = [System.IO.File]::ReadAllText($kubeconfigPath)
            if (-not $content.Contains($placeholder)) { throw "kubectl did not write the credentials into the kubeconfig" }
            $quoted = ConvertTo-YamlDoubleQuoted $script:kubeconfigSecrets[$i - 1]
            [System.IO.File]::WriteAllText($kubeconfigPath, $content.Replace($placeholder, $quoted))
        }
        $script:kubeconfigSecrets = @()
    }

    # Assume an IAM role with the current credentials. squid-calamari assumes it every time it signs a token, so the
    # token never outlives the role session; the AWS CLI path assumes it once here and exports the session credentials.
    function Invoke-AwsRoleAssumption([string]$RoleArn, [string]$Duration, [string]$ExternalId, [string]$Failure) {
        if ($kubeCredentialPlugin) {
            $script:awsRoleChain += "--assume-role-arn=$RoleArn"
            if ($Duration -ne "") { $script:awsRoleChain += "--assume-role-duration-seconds=$Duration" }
            # The external id is a secret: the argument names the variable that carries it.
            if ($ExternalId -ne "") {
                $externalIdVar = "SQUID_AWS_EXTERNAL_ID_$($script:awsRoleSecretVars.Count + 1)"
                Set-Item -Path "Env:$externalIdVar" -Value $ExternalId
                $script:awsRoleSecretVars += $externalIdVar
                $script:awsRoleChain += "--assume-role-external-id-env=$externalIdVar"
            }
            return
        }
        $assumeArgs = @("sts", "assume-role", "--role-arn", $RoleArn, "--role-session-name", "squid-deploy")
        if ($Duration -ne "") { $assumeArgs += @("--duration-seconds", $Duration) }
        # The external id is a secret: the AWS CLI reads it from a file only its owner can read (--cli-input-json), not from its arguments.
        $assumeInput = $null
        if ($ExternalId -ne "") {
            $assumeInput = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "aws-assume-$([Guid]::NewGuid().ToString('N'))")
            [System.IO.File]::WriteAllText($assumeInput, "")
            if (-not $IsWindows) { & chmod 600 $assumeInput }
            $quotedExternalId = ConvertTo-YamlDoubleQuoted $ExternalId
            [System.IO.File]::WriteAllText($assumeInput, '{"ExternalId": ' + $quotedExternalId + '}')
            $assumeArgs += @("--cli-input-json", "file://$assumeInput")
        }
        try { $assumedJson = & aws @assumeArgs; $assumeExit = $LASTEXITCODE }
        finally { if ($assumeInput) { Remove-Item -Force $assumeInput -ErrorAction SilentlyContinue } }
        if ($assumeExit -ne 0) { throw $Failure }
        $assumed = $assumedJson | ConvertFrom-Json
        $env:AWS_ACCESS_KEY_ID = $assumed.Credentials.AccessKeyId
        $env:AWS_SECRET_ACCESS_KEY = $assumed.Credentials.SecretAccessKey
        $env:AWS_SESSION_TOKEN = $assumed.Credentials.SessionToken
    }

    # Endpoint-level role assumption (applies after any AWS auth method)
    function Invoke-EndpointRoleAssumption {
        $awsEpRoleArn = B64D "{{AwsEndpointAssumeRoleArn}}"
        if ($awsEpRoleArn -eq "") { return }
        $awsEpSessionDuration = B64D "{{AwsEndpointAssumeRoleSessionDuration}}"
        $awsEpExternalId = B64D "{{AwsEndpointAssumeRoleExternalId}}"
        Write-Host "Assuming endpoint-level AWS role: $awsEpRoleArn"
        Invoke-AwsRoleAssumption $awsEpRoleArn $awsEpSessionDuration $awsEpExternalId "aws sts assume-role failed for endpoint role"
    }

    # squid-calamari reads its secrets from a file only its owner can read, which the kubeconfig names
    # (SQUID_KUBE_CREDENTIAL_FILE), the same as KubectlContext.sh: no secret in any argument or in the kubeconfig.
    function Write-KubeCredentialFile {
        $script:kubeCredentialFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "kube-cred-$([Guid]::NewGuid().ToString('N'))")
        [System.IO.File]::WriteAllText($script:kubeCredentialFile, "")
        if (-not $IsWindows) { & chmod 600 $script:kubeCredentialFile }
        $names = @("AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN")
        # The same credentials the AWS CLI path hands `aws eks get-token`: the web identity pair only for an OIDC account.
        if ($env:AWS_WEB_IDENTITY_TOKEN_FILE) { $names += @("AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_ROLE_ARN") }
        $names += $script:awsRoleSecretVars
        $lines = foreach ($name in $names) {
            $value = [Environment]::GetEnvironmentVariable($name)
            if ($value) { "$name=$([Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($value)))" }
        }
        [System.IO.File]::WriteAllLines($script:kubeCredentialFile, [string[]]@($lines))
        return $script:kubeCredentialFile
    }

    # The kubeconfig carries what the token plugin needs (--exec-env), the same as KubectlContext.sh, so
    # kubectl authenticates identically in every process that uses it. Extra arguments are for `aws eks get-token`.
    function Set-AwsExecCredentials([string[]]$ExtraArgs = @()) {
        Invoke-EndpointRoleAssumption
        if ($kubeCredentialPlugin) {
            $awsPluginArgs = @("--provider=aws-eks", "--cluster-name=$AWS_CLUSTER_NAME", "--region=$AWS_REGION") + $script:awsRoleChain
            $execCommand = @("--exec-command=$kubeCredentialPlugin", "--exec-arg=kube-credential") + @($awsPluginArgs | ForEach-Object { "--exec-arg=$_" })
            Write-Host "  EKS token:   signed by Squid ($kubeCredentialPlugin kube-credential)"
        } else {
            $execCommand = @("--exec-command=aws", "--exec-arg=eks", "--exec-arg=get-token", "--exec-arg=--cluster-name", "--exec-arg=$AWS_CLUSTER_NAME", "--exec-arg=--region", "--exec-arg=$AWS_REGION") + $ExtraArgs
        }
        $execArgs = @("config", "set-credentials", $userName, "--exec-api-version=client.authentication.k8s.io/v1beta1") + $execCommand
        if ($kubeCredentialPlugin) {
            $execArgs += "--exec-env=SQUID_KUBE_CREDENTIAL_FILE=$(Write-KubeCredentialFile)"
        } else {
            if ($env:AWS_ACCESS_KEY_ID) {
                $execArgs += Add-KubeconfigSecret "--exec-env=AWS_ACCESS_KEY_ID=" $env:AWS_ACCESS_KEY_ID
                $execArgs += Add-KubeconfigSecret "--exec-env=AWS_SECRET_ACCESS_KEY=" $env:AWS_SECRET_ACCESS_KEY
                $execArgs += Add-KubeconfigSecret "--exec-env=AWS_SESSION_TOKEN=" $env:AWS_SESSION_TOKEN
            }
            if ($env:AWS_WEB_IDENTITY_TOKEN_FILE) { $execArgs += @("--exec-env=AWS_WEB_IDENTITY_TOKEN_FILE=$($env:AWS_WEB_IDENTITY_TOKEN_FILE)", "--exec-env=AWS_ROLE_ARN=$($env:AWS_ROLE_ARN)") }
        }
        & $kubectlExe @execArgs
        if ($LASTEXITCODE -ne 0) { throw "kubectl config set-credentials failed" }
        Set-KubeconfigSecrets
    }

    # Set credentials based on account type
    switch ($ACCOUNT_TYPE) {
        "Token" {
            $credFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "cred-token-$([Guid]::NewGuid().ToString('N'))")
            Write-OwnerOnlyFile $credFile (B64D "{{Token}}")
            $token = [System.IO.File]::ReadAllText($credFile).Trim()
            Require-Input $token "the token of $AUTH_IDENTITY is empty. Edit the account and paste a valid bearer (service account) token."
            $tokenArg = Add-KubeconfigSecret "--token=" $token
            & $kubectlExe config set-credentials $userName $tokenArg
            if ($LASTEXITCODE -ne 0) { throw "kubectl config set-credentials failed" }
            Set-KubeconfigSecrets
        }
        "UsernamePassword" {
            $credFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "cred-pass-$([Guid]::NewGuid().ToString('N'))")
            Write-OwnerOnlyFile $credFile (B64D "{{Password}}")
            $authUsername = B64D "{{Username}}"
            $authPassword = [System.IO.File]::ReadAllText($credFile).Trim()
            Require-Input $authUsername "the username of $AUTH_IDENTITY is empty. Edit the account and enter the username."
            Require-Input $authPassword "the password of $AUTH_IDENTITY is empty. Edit the account and enter the password."
            $passwordArg = Add-KubeconfigSecret "--password=" $authPassword
            & $kubectlExe config set-credentials $userName --username="$authUsername" $passwordArg
            if ($LASTEXITCODE -ne 0) { throw "kubectl config set-credentials failed" }
            Set-KubeconfigSecrets
        }
        "ClientCertificate" {
            $clientCert = B64D "{{ClientCertificateData}}"
            $clientKey = B64D "{{ClientCertificateKeyData}}"
            Require-Input $clientCert "the client certificate of $AUTH_IDENTITY is empty. Select a client certificate that contains the certificate PEM."
            Require-Input $clientKey "the client certificate of $AUTH_IDENTITY has no private key. Upload the certificate together with its private key (PEM with key, or PFX with its password)."
            $clientCertPath = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "client-cert-$([Guid]::NewGuid().ToString('N')).pem")
            $clientKeyPath = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "client-key-$([Guid]::NewGuid().ToString('N')).pem")
            [System.IO.File]::WriteAllText($clientCertPath, $clientCert)
            Write-OwnerOnlyFile $clientKeyPath $clientKey
            & $kubectlExe config set-credentials $userName --client-certificate="$clientCertPath" --client-key="$clientKeyPath"
            if ($LASTEXITCODE -ne 0) { throw "kubectl config set-credentials failed" }
        }
        "AmazonWebServicesAccount" {
            Require-AwsCluster
            Require-AwsStaticKeys
            Set-AwsExecCredentials
        }
        "AmazonWebServicesRoleAccount" {
            Require-AwsCluster
            $awsRoleArn = B64D "{{AwsAssumeRoleArn}}"
            Require-Input $awsRoleArn "the role ARN of $AUTH_IDENTITY is empty. Edit the AWS role account and enter the ARN of the role to assume."
            $awsSessionDuration = B64D "{{AwsAssumeRoleSessionDuration}}"
            $awsExternalId = B64D "{{AwsAssumeRoleExternalId}}"
            Require-AwsStaticKeys
            Invoke-AwsRoleAssumption $awsRoleArn $awsSessionDuration $awsExternalId "aws sts assume-role failed"
            Set-AwsExecCredentials
        }
        "AmazonWebServicesOidcAccount" {
            Require-AwsCluster
            $awsRoleArn = B64D "{{AwsRoleArn}}"
            Require-Input $awsRoleArn "the role ARN of $AUTH_IDENTITY is empty. Edit the AWS OIDC account and enter the ARN of the role to assume."
            $awsWebIdentityToken = B64D "{{AwsWebIdentityToken}}"
            if ([string]::IsNullOrEmpty($awsWebIdentityToken)) {
                Fail-Connect "the web identity token of $AUTH_IDENTITY is empty. Edit the AWS OIDC account and provide the OIDC token."
            }
            $awsWebIdentityFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "aws-token-$([Guid]::NewGuid().ToString('N'))")
            Write-OwnerOnlyFile $awsWebIdentityFile $awsWebIdentityToken
            $env:AWS_WEB_IDENTITY_TOKEN_FILE = $awsWebIdentityFile
            $env:AWS_ROLE_ARN = $awsRoleArn
            Set-AwsExecCredentials @("--exec-arg=--role-arn", "--exec-arg=$awsRoleArn")
        }
        "AwsEc2InstanceRole" {
            Require-AwsCluster
            Set-AwsExecCredentials
        }
        "AzureServicePrincipal" {
            $aksSignedInNatively = Get-AksCredentialsNatively "spn" "AZURE_CLIENT_SECRET" "{{AzureKey}}"
            if (-not $aksSignedInNatively) {
                Require-AzureLogin
                $azureConfigDir = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "azure-cli-$([Guid]::NewGuid().ToString('N'))")
                [System.IO.Directory]::CreateDirectory($azureConfigDir) | Out-Null
                $env:AZURE_CONFIG_DIR = $azureConfigDir
                $credFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "cred-azure-$([Guid]::NewGuid().ToString('N'))")
                Write-OwnerOnlyFile $credFile (B64D "{{AzureKey}}")
                $azureKey = [System.IO.File]::ReadAllText($credFile).Trim()
                if ([string]::IsNullOrEmpty($azureKey)) {
                    Fail-Connect "the client secret of $AUTH_IDENTITY is empty. Edit the Azure account and enter the client secret."
                }
                # Known exposure: `az login` accepts the client secret / federated token only as an argument (-p, --federated-token);
                    # it has no environment, file or stdin form (Microsoft Learn: "Sign in with Azure CLI using a service principal").
                    # While it runs, the secret is in its command line. A server that ships squid-calamari never gets here: it signs
                    # in natively (Get-AksCredentialsNatively) with the secret in a 0600 file.
                & az login --service-principal -u $AZURE_CLIENT_ID -p "$azureKey" --tenant $AZURE_TENANT_ID
                if ($LASTEXITCODE -ne 0) { throw "az login failed" }
                Get-AksCredentials
            }
        }
        "AzureOidc" {
            $aksSignedInNatively = Get-AksCredentialsNatively "workloadidentity" "AZURE_FEDERATED_TOKEN" "{{AzureOidcToken}}"
            if (-not $aksSignedInNatively) {
                Require-AzureLogin
                $azureConfigDir = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "azure-cli-$([Guid]::NewGuid().ToString('N'))")
                [System.IO.Directory]::CreateDirectory($azureConfigDir) | Out-Null
                $env:AZURE_CONFIG_DIR = $azureConfigDir
                $azureOidcToken = B64D "{{AzureOidcToken}}"
                Require-Input $azureOidcToken "the federated (OIDC) token of $AUTH_IDENTITY is empty. Edit the Azure OIDC account and provide the token."
                # Known exposure: `az login` accepts the client secret / federated token only as an argument (-p, --federated-token);
                    # it has no environment, file or stdin form (Microsoft Learn: "Sign in with Azure CLI using a service principal").
                    # While it runs, the secret is in its command line. A server that ships squid-calamari never gets here: it signs
                    # in natively (Get-AksCredentialsNatively) with the secret in a 0600 file.
                & az login --service-principal --federated-token $azureOidcToken -u $AZURE_CLIENT_ID --tenant $AZURE_TENANT_ID
                if ($LASTEXITCODE -ne 0) { throw "az login (OIDC) failed" }
                Get-AksCredentials
            }
        }
        "GoogleCloudAccount" {
            $gkeCluster = B64D "{{GkeClusterName}}"
            $gkeProject = B64D "{{GkeProject}}"
            $gkeZone = B64D "{{GkeZone}}"
            $gkeRegion = B64D "{{GkeRegion}}"
            Require-Input $gkeCluster "the GKE cluster name is empty. Edit the target and enter the GKE cluster name."
            Require-Input $gkeProject "the GKE project is empty. Edit the target and enter the Google Cloud project ID of the cluster."
            Require-Input "$gkeZone$gkeRegion" "neither a GKE zone nor a region is set. Edit the target and enter the zone (zonal cluster) or region (regional cluster)."
            $gkeSignedInNatively = Get-GkeCredentialsNatively
            if (-not $gkeSignedInNatively) {
                if (-not (Get-Command gcloud -ErrorAction SilentlyContinue)) {
                    Fail-Connect "the Google Cloud CLI (gcloud) is not installed on the Squid server, and $AUTH_IDENTITY needs it to sign in to Google Cloud. Install the Google Cloud CLI on the server."
                }
                if (-not (Get-Command gke-gcloud-auth-plugin -ErrorAction SilentlyContinue)) {
                    Fail-Connect "gke-gcloud-auth-plugin is not installed on the Squid server, and kubectl needs it to authenticate to GKE. Install it with 'gcloud components install gke-gcloud-auth-plugin' (or the google-cloud-cli-gke-gcloud-auth-plugin package)."
                }
                $gcpJsonKey = B64D "{{GcpJsonKey}}"
                if ([string]::IsNullOrEmpty($gcpJsonKey)) {
                    Fail-Connect "the JSON key of $AUTH_IDENTITY is empty. Edit the Google Cloud account and upload the service account JSON key."
                }
                $gkeKeyFile = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "gcp-key-$([Guid]::NewGuid().ToString('N')).json")
                Write-OwnerOnlyFile $gkeKeyFile $gcpJsonKey
                # A gcloud configuration of its own per run, like AZURE_CONFIG_DIR: no shared or leftover sign-in.
                $gcloudConfigDir = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "gcloud-$([Guid]::NewGuid().ToString('N'))")
                [System.IO.Directory]::CreateDirectory($gcloudConfigDir) | Out-Null
                $env:CLOUDSDK_CONFIG = $gcloudConfigDir
                & gcloud auth activate-service-account --key-file="$gkeKeyFile"
                if ($LASTEXITCODE -ne 0) { throw "gcloud auth failed" }
                Remove-Item $gkeKeyFile -Force -ErrorAction SilentlyContinue
                $gkeArgs = @("container", "clusters", "get-credentials", $gkeCluster, "--project=$gkeProject")
                if ($gkeZone -ne "") { $gkeArgs += "--zone=$gkeZone" }
                if ($gkeRegion -ne "") { $gkeArgs += "--region=$gkeRegion" }
                $gkeInternal = B64D "{{GkeUseClusterInternalIp}}"
                if ($gkeInternal -eq "True") { $gkeArgs += "--internal-ip" }
                $env:KUBECONFIG = $kubeconfigPath
                & gcloud @gkeArgs
                if ($LASTEXITCODE -ne 0) { throw "gcloud get-credentials failed" }
            }
        }
        "PodServiceAccount" {
            $POD_SA_DIR = B64D "{{PodServiceAccountDirectory}}"
            $podSaToken = [System.IO.Path]::Combine($POD_SA_DIR, "token")
            if (Test-Path $POD_SA_DIR -PathType Container) {
                $podSaDenied = $null
                # .NET on Linux reports a denial as UnauthorizedAccessException wrapping an IOException, and PowerShell wraps both again, so walk the whole chain.
                try { [void][System.IO.File]::ReadAllBytes($podSaToken) } catch { for ($e = $_.Exception; $e; $e = $e.InnerException) { if ($e -is [System.UnauthorizedAccessException]) { $podSaDenied = $e.Message; break } } }
                if ($podSaDenied) {
                    $POD_SA_WHO = if ([System.Environment]::OSVersion.Platform -eq [System.PlatformID]::Unix) { "$(id -un) (uid $(id -u), gid $(id -g))" } else { [System.Environment]::UserName }
                    $POD_SA_SEEN = $podSaDenied
                    Fail-Connect "the target uses the Pod Service Account, but this script runs as $POD_SA_WHO and cannot read $POD_SA_DIR/token [$POD_SA_SEEN]. The Squid server pod's securityContext (runAsUser or fsGroup) mounts the token readable only by that user or group. Remove runAsUser and fsGroup from the Squid server pod, set ScriptEnvironment:RunAsRunnerUser=false on the server, or select an account on the target instead."
                }
            }
            if (-not (Test-Path $podSaToken -PathType Leaf)) {
                Fail-Connect "the target uses the Pod Service Account, but $POD_SA_DIR/token does not exist, so Squid is not running in a Kubernetes pod with a mounted service account. Run Squid inside the cluster, or select an account on the target instead."
            }
            if ((Get-Item $podSaToken).Length -eq 0) {
                Fail-Connect "the target uses the Pod Service Account, but $POD_SA_DIR/token is empty."
            }
            & $kubectlExe config set "users.$userName.tokenFile" $podSaToken
            if ($LASTEXITCODE -ne 0) { throw "kubectl config set-credentials failed" }
            $podSaCa = [System.IO.Path]::Combine($POD_SA_DIR, "ca.crt")
            if ($clusterCertificate -eq "" -and $skipTls -ne "True" -and (Test-Path $podSaCa -PathType Leaf)) {
                & $kubectlExe config set-cluster $clusterName --certificate-authority="$podSaCa"
                if ($LASTEXITCODE -ne 0) { throw "kubectl config set-cluster failed" }
            }
        }
        default {
            Fail-Connect "the authentication method '$ACCOUNT_TYPE' of $AUTH_IDENTITY cannot be used for a Kubernetes target. Use a Token, Username/Password, Client Certificate, AWS, Azure or Google Cloud account, or the Pod Service Account."
        }
    }

    # --- Proxy configuration ---
    $proxyHost = B64D "{{ProxyHost}}"
    $proxyPort = B64D "{{ProxyPort}}"
    $proxyUser = B64D "{{ProxyUsername}}"
    $proxyPass = B64D "{{ProxyPassword}}"
    if ($proxyHost -ne "") {
        if ($proxyUser -ne "") {
            $env:HTTPS_PROXY = "http://${proxyUser}:${proxyPass}@${proxyHost}:${proxyPort}"
        } else {
            $env:HTTPS_PROXY = "http://${proxyHost}:${proxyPort}"
        }
        $env:HTTP_PROXY = $env:HTTPS_PROXY
        $env:NO_PROXY = "localhost,127.0.0.1"
    }

    # Set context and use it. For AKS / GKE keep the context the cloud CLI wrote (its user holds the
    # credentials) and only set the namespace; a context of our own would point at a user without any.
    if ($cloudKubeconfig) {
        & $kubectlExe config set-context --current --namespace=$namespace
        if ($LASTEXITCODE -ne 0) { throw "kubectl config set-context failed" }
    } else {
        & $kubectlExe config set-context $contextName --cluster=$clusterName --user=$userName --namespace=$namespace
        if ($LASTEXITCODE -ne 0) { throw "kubectl config set-context failed" }

        & $kubectlExe config use-context $contextName
        if ($LASTEXITCODE -ne 0) { throw "kubectl config use-context failed" }
    }

    # Create namespace if it doesn't exist
    if ($namespace -ne "default" -and $namespace -ne "") {
        $existingNs = & $kubectlExe get namespace $namespace --ignore-not-found 2>&1
        if (-not $existingNs) {
            & $kubectlExe create namespace $namespace
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "Failed to create namespace $namespace, it may already exist"
            }
        }
    }

    # --- Execute user script ---
    {{UserScript}}
}
finally {
    # Cleanup temp files (kubeconfig + certificates)
    foreach ($tempFile in @($kubeconfigPath, $certPath, $clientCertPath, $clientKeyPath, $gkeKeyFile, $awsWebIdentityFile, $credFile, $script:kubeCredentialFile)) {
        if ($tempFile -and (Test-Path $tempFile -ErrorAction SilentlyContinue)) {
            Remove-Item $tempFile -Force -ErrorAction SilentlyContinue
        }
    }
    if ($azureConfigDir -and (Test-Path $azureConfigDir -ErrorAction SilentlyContinue)) {
        Remove-Item $azureConfigDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($gcloudConfigDir -and (Test-Path $gcloudConfigDir -ErrorAction SilentlyContinue)) {
        Remove-Item $gcloudConfigDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
