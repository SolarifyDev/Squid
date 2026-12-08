#!/usr/bin/env bash
set -euo pipefail
umask 077
b64d() { echo -n "$1" | base64 --decode; }

# --- Configure kubectl context ---
KUBECONFIG_PATH="$(mktemp /tmp/kubectl-config-XXXXXX)"
export KUBECONFIG="$KUBECONFIG_PATH"

KUBECTL_EXE="$(b64d '{{KubectlExe}}')"
if [ -z "$KUBECTL_EXE" ]; then
    KUBECTL_EXE="kubectl"
fi

CERT_PATH=""
CLIENT_CERT_PATH=""
CLIENT_KEY_PATH=""
GKE_KEY_FILE=""
AWS_WEB_IDENTITY_FILE=""
KUBE_CREDENTIAL_FILE=""
CRED_FILE=""
AZURE_CONFIG_DIR=""
GCLOUD_CONFIG_DIR=""
SCRATCH_DIR="/tmp"
AWS_EXEC_CONFIGURED=""
AWS_ASSUME_INPUT_FILE=""

cleanup() {
    rm -f "$KUBECONFIG_PATH" 2>/dev/null || true
    rm -f "$CERT_PATH" 2>/dev/null || true
    rm -f "$CLIENT_CERT_PATH" 2>/dev/null || true
    rm -f "$CLIENT_KEY_PATH" 2>/dev/null || true
    rm -f "$GKE_KEY_FILE" 2>/dev/null || true
    rm -f "$AWS_WEB_IDENTITY_FILE" 2>/dev/null || true
    rm -f "$KUBE_CREDENTIAL_FILE" 2>/dev/null || true
    rm -f "$CRED_FILE" 2>/dev/null || true
    if [ -n "$AZURE_CONFIG_DIR" ] && [ -d "$AZURE_CONFIG_DIR" ]; then
        rm -rf "$AZURE_CONFIG_DIR" 2>/dev/null || true
    fi
    if [ -n "$GCLOUD_CONFIG_DIR" ] && [ -d "$GCLOUD_CONFIG_DIR" ]; then
        rm -rf "$GCLOUD_CONFIG_DIR" 2>/dev/null || true
    fi
}
# Diagnostics only run when the script already failed, and never change its exit code.
on_exit() {
    local rc=$?
    set +e
    if [ "$rc" -ne 0 ] && [ "$AWS_EXEC_CONFIGURED" = "true" ]; then diagnose_aws_auth_failure; fi
    cleanup
    exit "$rc"
}

run_bounded() {
    if command -v timeout >/dev/null 2>&1; then timeout 30 "$@"; else "$@"; fi
}

# The questions the diagnostics ask AWS, answered by squid-calamari with the identity it signs the token with when it
# is the token plugin, else by the AWS CLI. Both print the answer, or AWS's error the way the AWS CLI does. The caller
# identity is asked of the cluster region's STS, the one EKS checks the token with.
aws_caller_arn() {
    if [ -n "$KUBE_CREDENTIAL_PLUGIN" ]; then
        run_bounded "$KUBE_CREDENTIAL_PLUGIN" kube-diagnose --query=caller-arn "${AWS_PLUGIN_ARGS[@]}"
    else
        run_bounded aws sts get-caller-identity --region "$AWS_REGION" --query Arn --output text --cli-connect-timeout 10 --cli-read-timeout 10
    fi
}

# The same question asked of the default STS of the region's partition, in region $1, which every AWS account has enabled.
aws_partition_caller_arn() {
    if [ -n "$KUBE_CREDENTIAL_PLUGIN" ]; then
        run_bounded "$KUBE_CREDENTIAL_PLUGIN" kube-diagnose --query=partition-caller-arn "${AWS_PLUGIN_ARGS[@]}"
    else
        run_bounded aws sts get-caller-identity --region "$1" --query Arn --output text --cli-connect-timeout 10 --cli-read-timeout 10
    fi
}

# "<partition> <region of its default STS>" for a region, or nothing for a partition Squid does not know
# (AwsEndpoints.Partition / PartitionDefaultRegion).
aws_partition() {
    if [[ "$1" =~ ^cn-[a-z]+-[0-9]+$ ]]; then echo "aws-cn cn-north-1"
    elif [[ "$1" =~ ^us-gov-[a-z]+-[0-9]+$ ]]; then echo "aws-us-gov us-gov-west-1"
    elif [[ "$1" =~ ^(us|eu|ap|sa|ca|me|af|il|mx)-[a-z]+-[0-9]+$ ]]; then echo "aws us-east-1"
    fi
}

# The STS endpoint of region $1, resolved as squid-calamari and the AWS CLI do (AwsServiceEndpoint.Resolve).
aws_sts_endpoint() {
    local url="${AWS_ENDPOINT_URL_STS:-}"
    if [ -z "$url" ]; then url="${AWS_ENDPOINT_URL:-}"; fi
    if [ -z "$url" ]; then
        case "$1" in cn-*) url="https://sts.$1.amazonaws.com.cn/" ;; *) url="https://sts.$1.amazonaws.com/" ;; esac
    fi
    echo "${url%/}/"
}

# Facts every key verdict ends with (AwsKeyVerdicts.Facts): never the secret, a session token or the whole key ID.
aws_key_facts() {
    local key="${AWS_STATIC_ACCESS_KEY:-}" kind
    case "$key" in
        AKIA*) kind="a long-term key (AKIA)" ;;
        ASIA*) kind="a temporary key (ASIA)" ;;
        *) kind="not an AWS access key ID (those start with AKIA or ASIA)" ;;
    esac
    if [ -n "$key" ]; then echo "access key ****${key: -4}, $kind; region $AWS_REGION; STS $1"; else echo "region $AWS_REGION; STS $1"; fi
}

# STS refused the credentials: name what is wrong (the secret, the key ID, the region), not just that something is.
diagnose_aws_rejected_credentials() {
    local refusal facts
    refusal="$(echo "$1" | grep -v '^$' | tail -n 1)"
    facts="$(aws_key_facts "$(aws_sts_endpoint "$AWS_REGION")")"
    case "$1" in
        *SignatureDoesNotMatch*)
            echo "DIAGNOSIS: AWS rejected the secret key of $AUTH_IDENTITY: SignatureDoesNotMatch, so the Secret Access Key does not belong to its access key ID. Enter the secret key issued with that access key, or create a new key pair ($facts)." >&2 ;;
        *InvalidClientTokenId*)
            diagnose_aws_unrecognized_credentials "$facts" ;;
        *ExpiredToken*|*InvalidToken*|*UnrecognizedClient*|*AuthFailure*|*"Unable to locate credentials"*)
            echo "DIAGNOSIS: AWS rejected the credentials of $AUTH_IDENTITY ($refusal). The access key is wrong, inactive or deleted, or the secret key does not belong to it. Fix or rotate the keys." >&2 ;;
        *)
            echo "AWS diagnostics: could not verify the credentials with AWS STS: $refusal" >&2 ;;
    esac
}

# InvalidClientTokenId from the region's STS: either AWS does not know the key, or the key's AWS account has not enabled
# this opt-in region. The partition's default STS, enabled for every account, tells the two apart.
diagnose_aws_unrecognized_credentials() {
    local facts="$1" partition default_region default_sts answer account
    read -r partition default_region <<< "$(aws_partition "$AWS_REGION")"
    if [ -z "$partition" ]; then aws_unconfirmed_verdict "$facts" "region $AWS_REGION is in no AWS partition Squid knows"; return 0; fi
    default_sts="$(aws_sts_endpoint "$default_region")"
    echo "AWS diagnostics: STS in region $AWS_REGION does not recognize the credentials; asking the $partition partition's STS $default_sts..." >&2
    if answer="$(aws_partition_caller_arn "$default_region" 2>&1)"; then
        answer="$(echo "$answer" | grep -v '^$' | tail -n 1)"
        IFS=: read -r _ _ _ _ account _ <<< "$answer"
        echo "DIAGNOSIS: AWS STS in region $AWS_REGION does not recognize the credentials of $AUTH_IDENTITY (InvalidClientTokenId), but the $partition partition's STS $default_sts accepts them as $answer: the key is valid, and region $AWS_REGION is not enabled for AWS account $account. Enable the opt-in region $AWS_REGION for that account (AWS console: Account, AWS Regions), or use a key of the AWS account that runs the cluster ($facts)." >&2
        return 0
    fi
    case "$answer" in
        *InvalidClientTokenId*)
            echo "DIAGNOSIS: AWS does not recognize the access key ID of $AUTH_IDENTITY: InvalidClientTokenId, and the $partition partition's STS $default_sts does not know it either. The key was deleted, deactivated or mistyped, or belongs to another AWS partition (aws, aws-cn, aws-us-gov). Enter an active access key of the $partition partition ($facts)." >&2 ;;
        *)
            aws_unconfirmed_verdict "$facts" "$default_sts: $(echo "$answer" | grep -v '^$' | tail -n 1)" ;;
    esac
}

aws_unconfirmed_verdict() {
    echo "DIAGNOSIS: AWS STS in region $AWS_REGION does not recognize the credentials of $AUTH_IDENTITY (InvalidClientTokenId), and the cross-check with the partition's default STS did not complete ($2). Either the access key ID is unknown to AWS (deleted, deactivated, mistyped or from another partition) or region $AWS_REGION is not enabled for the key's AWS account ($1)." >&2
}

aws_cluster_endpoint() {
    if [ -n "$KUBE_CREDENTIAL_PLUGIN" ]; then
        run_bounded "$KUBE_CREDENTIAL_PLUGIN" kube-diagnose --query=cluster-endpoint "${AWS_PLUGIN_ARGS[@]}"
    else
        run_bounded aws eks describe-cluster --name "$AWS_CLUSTER_NAME" --region "$AWS_REGION" --query cluster.endpoint --output text --cli-connect-timeout 10 --cli-read-timeout 10
    fi
}

# When kubectl was rejected while authenticating through AWS, ask AWS (with the same
# credentials) why: are the keys valid, which IAM identity are they, does the cluster exist?
diagnose_aws_auth_failure() {
    local probe identity principal describe endpoint
    probe="$(run_bounded "$KUBECTL_EXE" get --raw /api --request-timeout=15s 2>&1)" && return 0
    case "$probe" in
        *"must be logged in"*|*"Unauthorized"*|*"system:anonymous"*) ;;
        *) return 0 ;;
    esac
    [ -n "$KUBE_CREDENTIAL_PLUGIN" ] || command -v aws >/dev/null 2>&1 || return 0
    echo "AWS diagnostics: the cluster rejected the EKS token; checking the credentials with AWS..." >&2
    if ! identity="$(aws_caller_arn 2>&1)"; then
        diagnose_aws_rejected_credentials "$identity"
        return 0
    fi
    principal="$(echo "$identity" | sed -E 's#^arn:([^:]+):sts::([0-9]+):assumed-role/([^/]+)/.*$#arn:\1:iam::\2:role/\3#')"
    echo "AWS diagnostics: AWS accepts the credentials; IAM identity: $identity" >&2
    if ! describe="$(aws_cluster_endpoint 2>&1)"; then
        case "$describe" in
            *ResourceNotFoundException*)
                echo "DIAGNOSIS: EKS cluster '$AWS_CLUSTER_NAME' was not found in region '$AWS_REGION' (checked as $identity). The token is signed for that cluster name, so the cluster rejects it. Fix the EKS cluster name or region on the target." >&2
                return 0 ;;
            *AccessDenied*)
                echo "AWS diagnostics: cannot verify the cluster name and region: $identity may not call eks:DescribeCluster (deployments do not need it)." >&2 ;;
            *)
                echo "AWS diagnostics: cannot verify the cluster name and region: $(echo "$describe" | grep -v '^$' | tail -n 1)" >&2 ;;
        esac
        echo "DIAGNOSIS: AWS accepts the credentials of $AUTH_IDENTITY (IAM identity $identity), but the cluster rejected the token. If the EKS cluster name '$AWS_CLUSTER_NAME' and region '$AWS_REGION' are right, $principal is not authorized in the cluster: add an EKS access entry for it (aws eks create-access-entry --cluster-name $AWS_CLUSTER_NAME --region $AWS_REGION --principal-arn $principal, then associate an access policy) or map it in the aws-auth ConfigMap." >&2
        return 0
    fi
    endpoint="${describe%/}"
    if [ -n "$CLUSTER_URL" ] && [ "$(echo "${CLUSTER_URL%/}" | tr '[:upper:]' '[:lower:]')" != "$(echo "$endpoint" | tr '[:upper:]' '[:lower:]')" ]; then
        echo "DIAGNOSIS: EKS cluster '$AWS_CLUSTER_NAME' in '$AWS_REGION' has endpoint $endpoint, but the target's Cluster URL is $CLUSTER_URL. The token is signed for '$AWS_CLUSTER_NAME', so a different cluster rejects it. Make the cluster name, region and Cluster URL refer to the same cluster." >&2
        return 0
    fi
    echo "DIAGNOSIS: AWS accepts the credentials of $AUTH_IDENTITY (IAM identity $identity) and EKS cluster '$AWS_CLUSTER_NAME' exists in '$AWS_REGION', but the cluster does not map that identity to a Kubernetes user. Add an EKS access entry for $principal (aws eks create-access-entry --cluster-name $AWS_CLUSTER_NAME --region $AWS_REGION --principal-arn $principal, then associate an access policy) or map it in the aws-auth ConfigMap." >&2
}

trap on_exit EXIT

# >>> shared kubectl context (KubectlContext.sh and KubectlContextSetup.sh keep this block byte-identical)
TARGET_NAME="$(b64d '{{TargetName}}')"
AUTH_IDENTITY="$(b64d '{{AuthIdentity}}')"
CLUSTER_URL="$(b64d '{{ClusterUrl}}')"
ACCOUNT_TYPE="$(b64d '{{AccountType}}')"
SKIP_TLS="$(b64d '{{SkipTlsVerification}}')"
NAMESPACE="$(b64d '{{Namespace}}')"
CLUSTER_NAME="squid-cluster"
CONTEXT_NAME="squid-context"
USER_NAME="squid-user"

# Every connection failure names the target and the field to fix; secrets are never printed.
fail_connect() {
    echo "ERROR: Cannot connect to Kubernetes target '$TARGET_NAME': $1" >&2
    exit 1
}

require_input() {
    if [ -z "$1" ]; then fail_connect "$2"; fi
}

echo "Connecting to Kubernetes target '$TARGET_NAME'"
echo "  Cluster URL: ${CLUSTER_URL:-(provided by the cloud provider)}"
echo "  Auth method: $ACCOUNT_TYPE"
echo "  Credentials: $AUTH_IDENTITY"
echo "  Namespace:   ${NAMESPACE:-default}"

# AKS and GKE: the cloud CLI writes the cluster, its credentials and a context into the kubeconfig.
CLOUD_KUBECONFIG=""
case "$ACCOUNT_TYPE" in
    "AzureServicePrincipal"|"AzureOidc"|"GoogleCloudAccount") CLOUD_KUBECONFIG="true" ;;
    *) require_input "$CLUSTER_URL" "the Cluster URL is empty. Edit the target and enter the Kubernetes API server URL, for example https://my-cluster.example.com:6443." ;;
esac

CLUSTER_CERTIFICATE="$(b64d '{{ClusterCertificate}}')"

# Set cluster
if [ -z "$CLOUD_KUBECONFIG" ]; then
    CLUSTER_CMD=("$KUBECTL_EXE" config set-cluster "$CLUSTER_NAME" "--server=$CLUSTER_URL")

    if [ "$SKIP_TLS" = "True" ]; then
        CLUSTER_CMD+=("--insecure-skip-tls-verify=true")
    fi

    if [ -n "$CLUSTER_CERTIFICATE" ]; then
        CERT_PATH="$(mktemp "$SCRATCH_DIR/ca-cert-XXXXXX")"
        echo "$CLUSTER_CERTIFICATE" > "$CERT_PATH"
        CLUSTER_CMD+=("--certificate-authority=$CERT_PATH")
    fi

    "${CLUSTER_CMD[@]}" || { echo "ERROR: kubectl config set-cluster failed" >&2; exit 1; }
fi

require_aws_cluster() {
    AWS_CLUSTER_NAME="$(b64d '{{AwsClusterName}}')"
    AWS_REGION="$(b64d '{{AwsRegion}}')"
    AWS_REGION_NOTE="$(b64d '{{AwsRegionNote}}')"
    require_input "$AWS_CLUSTER_NAME" "the EKS cluster name is empty. Edit the target and enter the EKS cluster name exactly as 'aws eks list-clusters' shows it."
    require_input "$AWS_REGION" "the AWS region is empty and the Cluster URL is not an EKS endpoint it can be read from. Edit the target and enter the region the EKS cluster runs in, for example us-east-1."
    echo "  EKS cluster: $AWS_CLUSTER_NAME (region $AWS_REGION)"
    if [ -n "$AWS_REGION_NOTE" ]; then echo "  $AWS_REGION_NOTE"; fi
}

require_aws_static_keys() {
    AWS_STATIC_ACCESS_KEY="$(b64d '{{AccessKey}}')"
    require_input "$AWS_STATIC_ACCESS_KEY" "the Access Key ID of $AUTH_IDENTITY is empty. Edit the AWS account and enter the access key ID."
    # A temporary key is valid only with its session token, which an AWS account does not store (AwsKeyVerdicts).
    case "$AWS_STATIC_ACCESS_KEY" in ASIA*) AWS_KEY_SUFFIX="${AWS_STATIC_ACCESS_KEY: -4}"; fail_connect "the Access Key ID of $AUTH_IDENTITY is a temporary key (ASIA, ****$AWS_KEY_SUFFIX), which AWS accepts only with the session token issued with it, and Squid stores no session token. Use a long-term access key (AKIA) of an IAM user, or an AWS role or OIDC account for temporary credentials." ;; esac
    CRED_FILE="$(mktemp "$SCRATCH_DIR/cred-aws-XXXXXX")"
    b64d '{{SecretKey}}' > "$CRED_FILE"
    AWS_STATIC_SECRET_KEY="$(cat "$CRED_FILE")"
    require_input "$AWS_STATIC_SECRET_KEY" "the Secret Access Key of $AUTH_IDENTITY is empty. Edit the AWS account and enter the secret access key."
    echo "  Access key:  ****${AWS_STATIC_ACCESS_KEY: -4}"
    # Static keys must be used alone: an ambient session token or profile would be mixed into the signature.
    unset AWS_SESSION_TOKEN AWS_PROFILE AWS_DEFAULT_PROFILE
    export AWS_ACCESS_KEY_ID="$AWS_STATIC_ACCESS_KEY"
    export AWS_SECRET_ACCESS_KEY="$AWS_STATIC_SECRET_KEY"
}

require_azure_login() {
    command -v az >/dev/null 2>&1 || fail_connect "the Azure CLI (az) is not installed on the Squid server, and $AUTH_IDENTITY needs it to sign in to Azure. Install the Azure CLI on the server."
    require_azure_inputs
}

require_azure_inputs() {
    AZURE_CLIENT_ID="$(b64d '{{AzureClientId}}')"
    AZURE_TENANT_ID="$(b64d '{{AzureTenantId}}')"
    AZURE_SUBSCRIPTION_ID="$(b64d '{{AzureSubscriptionId}}')"
    AKS_CLUSTER_NAME="$(b64d '{{AksClusterName}}')"
    AKS_RESOURCE_GROUP="$(b64d '{{AksClusterResourceGroup}}')"
    require_input "$AZURE_CLIENT_ID" "the Client (application) ID of $AUTH_IDENTITY is empty. Edit the Azure account and enter the application ID."
    require_input "$AZURE_TENANT_ID" "the Tenant ID of $AUTH_IDENTITY is empty. Edit the Azure account and enter the tenant (directory) ID."
    require_input "$AZURE_SUBSCRIPTION_ID" "the Subscription ID of $AUTH_IDENTITY is empty. Edit the Azure account and enter the subscription ID."
    require_input "$AKS_CLUSTER_NAME" "the AKS cluster name is empty. Edit the target and enter the AKS cluster name."
    require_input "$AKS_RESOURCE_GROUP" "the AKS resource group is empty. Edit the target and enter the resource group of the AKS cluster."
}

get_aks_credentials() {
    az account set --subscription "$AZURE_SUBSCRIPTION_ID" \
        || { echo "ERROR: az account set failed" >&2; exit 1; }
    AKS_ADMIN_FLAG=""
    if [ "$(b64d '{{AksUseAdminCredentials}}')" = "True" ]; then
        AKS_ADMIN_FLAG="--admin"
    fi
    az aks get-credentials \
        --resource-group "$AKS_RESOURCE_GROUP" \
        --name "$AKS_CLUSTER_NAME" \
        --file "$KUBECONFIG_PATH" --overwrite-existing \
        $AKS_ADMIN_FLAG \
        || { echo "ERROR: az aks get-credentials failed" >&2; exit 1; }
    # Microsoft Entra ID clusters get a kubeconfig that signs in through kubelogin; point it at the az login above.
    if grep -qE "kubelogin|auth-provider" "$KUBECONFIG_PATH"; then
        command -v kubelogin >/dev/null 2>&1 || fail_connect "AKS cluster '$AKS_CLUSTER_NAME' signs in with Microsoft Entra ID, which needs kubelogin, but kubelogin is not installed on the Squid server. Install kubelogin on the server, or enable 'Use admin credentials' on the target if the cluster allows local accounts."
        kubelogin convert-kubeconfig -l azurecli --kubeconfig "$KUBECONFIG_PATH" \
            || fail_connect "kubelogin could not switch the AKS kubeconfig to Azure CLI sign-in (kubelogin convert-kubeconfig -l azurecli failed)."
    fi
}

# AKS without the Azure CLI or kubelogin: when the server ships squid-calamari, it signs the account in to Microsoft
# Entra ID, fetches the cluster's kubeconfig from Azure Resource Manager (what `az aks get-credentials` does) and
# switches its Entra ID user to `squid-calamari kube-credential` (what kubelogin does). The secret reaches the
# credential file as the base64 Squid rendered, through printf (a builtin): no process sees it in its arguments.
# A cluster with local accounts, or a server without squid-calamari, keeps the Azure CLI exactly as before.
get_aks_credentials_natively() {
    local login="$1" secret_name="$2" secret_b64="$3" sign_in
    AKS_SIGNED_IN_NATIVELY=""
    if [ -z "$KUBE_CREDENTIAL_PLUGIN" ]; then return 0; fi
    require_azure_inputs
    if [ -z "$secret_b64" ] && [ "$login" = "spn" ]; then fail_connect "the client secret of $AUTH_IDENTITY is empty. Edit the Azure account and enter the client secret."; fi
    if [ -z "$secret_b64" ]; then fail_connect "the federated (OIDC) token of $AUTH_IDENTITY is empty. Edit the Azure OIDC account and provide the token."; fi
    KUBE_CREDENTIAL_FILE="$(mktemp "$SCRATCH_DIR/kube-cred-XXXXXX")"
    printf '%s=%s\n' "$secret_name" "$secret_b64" > "$KUBE_CREDENTIAL_FILE"
    sign_in="$(SQUID_KUBE_CREDENTIAL_FILE="$KUBE_CREDENTIAL_FILE" "$KUBE_CREDENTIAL_PLUGIN" kube-cluster --provider=azure-aks \
        "--authority-host=$(b64d '{{AzureAuthorityHost}}')" "--tenant-id=$AZURE_TENANT_ID" "--client-id=$AZURE_CLIENT_ID" "--login=$login" \
        "--resource-manager=$(b64d '{{AzureResourceManager}}')" "--subscription-id=$AZURE_SUBSCRIPTION_ID" \
        "--resource-group=$AKS_RESOURCE_GROUP" "--cluster-name=$AKS_CLUSTER_NAME" \
        "--kubeconfig=$KUBECONFIG_PATH" "--exec-command=$KUBE_CREDENTIAL_PLUGIN")" || exit 1
    if [ "$sign_in" != "microsoft-entra-id" ]; then
        echo "  AKS cluster '$AKS_CLUSTER_NAME' signs in with local accounts: using the Azure CLI"
        rm -f "$KUBE_CREDENTIAL_FILE"
        KUBE_CREDENTIAL_FILE=""
        return 0
    fi
    AKS_SIGNED_IN_NATIVELY="true"
    echo "  AKS token:   signed by Squid ($KUBE_CREDENTIAL_PLUGIN kube-credential)"
}

# GKE without gcloud or gke-gcloud-auth-plugin: when the server ships squid-calamari and the account's JSON key is a
# Google service account key, squid-calamari signs it in, describes the cluster through the Kubernetes Engine API (what
# `gcloud container clusters get-credentials` does) and writes the kubeconfig with a user that runs `squid-calamari
# kube-credential` (what gke-gcloud-auth-plugin does). The key reaches the credential file as the base64 Squid rendered,
# through printf (a builtin): no process sees it in its arguments. A cluster reachable only through its DNS endpoint, or
# a server without squid-calamari, keeps gcloud exactly as before.
get_gke_credentials_natively() {
    local sign_in
    GKE_SIGNED_IN_NATIVELY=""
    if [ -z "$KUBE_CREDENTIAL_PLUGIN" ]; then return 0; fi
    KUBE_CREDENTIAL_FILE="$(mktemp "$SCRATCH_DIR/kube-cred-XXXXXX")"
    printf '%s=%s\n' GOOGLE_SERVICE_ACCOUNT_KEY '{{GcpJsonKey}}' > "$KUBE_CREDENTIAL_FILE"
    GKE_CLUSTER_ARGS=("--provider=gcp-gke" "--container-api=$(b64d '{{GkeContainerApi}}')" "--project=$GKE_PROJECT" "--location=${GKE_REGION:-$GKE_ZONE}" "--cluster-name=$GKE_CLUSTER")
    if [ "$(b64d '{{GkeUseClusterInternalIp}}')" = "True" ]; then GKE_CLUSTER_ARGS+=("--internal-ip"); fi
    sign_in="$(SQUID_KUBE_CREDENTIAL_FILE="$KUBE_CREDENTIAL_FILE" "$KUBE_CREDENTIAL_PLUGIN" kube-cluster "${GKE_CLUSTER_ARGS[@]}" \
        "--kubeconfig=$KUBECONFIG_PATH" "--exec-command=$KUBE_CREDENTIAL_PLUGIN")" || exit 1
    if [ "$sign_in" != "google-oauth" ]; then
        echo "  GKE cluster '$GKE_CLUSTER' is reachable only through its DNS endpoint: using gcloud"
        rm -f "$KUBE_CREDENTIAL_FILE"
        KUBE_CREDENTIAL_FILE=""
        return 0
    fi
    GKE_SIGNED_IN_NATIVELY="true"
    echo "  GKE token:   signed by Squid ($KUBE_CREDENTIAL_PLUGIN kube-credential)"
}

# EKS tokens: when the server ships squid-calamari and it can sign for this account and region, kubectl runs it
# as the credential plugin (it signs the token itself, no AWS CLI needed); otherwise `aws eks get-token`, as before.
KUBE_CREDENTIAL_PLUGIN="$(b64d '{{KubeCredentialPlugin}}')"
AWS_ROLE_CHAIN=()
AWS_ROLE_SECRET_VARS=()

# Assume an IAM role with the current credentials. squid-calamari assumes it every time it signs a token, so the
# token never outlives the role session; the AWS CLI path assumes it once here and exports the session credentials.
assume_aws_role() {
    local role_arn="$1" duration="$2" external_id="$3" failure="$4"
    if [ -n "$KUBE_CREDENTIAL_PLUGIN" ]; then
        AWS_ROLE_CHAIN+=("--assume-role-arn=$role_arn")
        if [ -n "$duration" ]; then AWS_ROLE_CHAIN+=("--assume-role-duration-seconds=$duration"); fi
        # The external id is a secret: the argument names the variable that carries it.
        if [ -n "$external_id" ]; then
            local external_id_var="SQUID_AWS_EXTERNAL_ID_$(( ${#AWS_ROLE_SECRET_VARS[@]} + 1 ))"
            export "$external_id_var=$external_id"
            AWS_ROLE_SECRET_VARS+=("$external_id_var")
            AWS_ROLE_CHAIN+=("--assume-role-external-id-env=$external_id_var")
        fi
        return 0
    fi
    ASSUME_CMD=(aws sts assume-role --role-arn "$role_arn" --role-session-name "squid-deploy")
    if [ -n "$duration" ]; then ASSUME_CMD+=(--duration-seconds "$duration"); fi
    # The external id is a secret: the AWS CLI reads it from a 0600 file (--cli-input-json), not from its arguments.
    if [ -n "$external_id" ]; then
        AWS_ASSUME_INPUT_FILE="$(mktemp "$SCRATCH_DIR/aws-assume-XXXXXX")"
        yaml_double_quote "$external_id"
        printf '{"ExternalId": %s}\n' "$YAML_QUOTED" > "$AWS_ASSUME_INPUT_FILE"
        ASSUME_CMD+=(--cli-input-json "file://$AWS_ASSUME_INPUT_FILE")
    fi
    ASSUMED="$("${ASSUME_CMD[@]}")" || { rm -f "$AWS_ASSUME_INPUT_FILE"; echo "ERROR: $failure" >&2; exit 1; }
    rm -f "$AWS_ASSUME_INPUT_FILE"
    export AWS_ACCESS_KEY_ID="$(echo "$ASSUMED" | python3 -c "import sys,json; print(json.load(sys.stdin)['Credentials']['AccessKeyId'])")"
    export AWS_SECRET_ACCESS_KEY="$(echo "$ASSUMED" | python3 -c "import sys,json; print(json.load(sys.stdin)['Credentials']['SecretAccessKey'])")"
    export AWS_SESSION_TOKEN="$(echo "$ASSUMED" | python3 -c "import sys,json; print(json.load(sys.stdin)['Credentials']['SessionToken'])")"
}

# Endpoint-level role assumption (applies after any AWS auth method)
assume_endpoint_role_if_configured() {
    AWS_EP_ROLE_ARN="$(b64d '{{AwsEndpointAssumeRoleArn}}')"
    if [ -z "$AWS_EP_ROLE_ARN" ]; then return 0; fi
    AWS_EP_SESSION_DURATION="$(b64d '{{AwsEndpointAssumeRoleSessionDuration}}')"
    AWS_EP_EXTERNAL_ID="$(b64d '{{AwsEndpointAssumeRoleExternalId}}')"
    echo "Assuming endpoint-level AWS role: $AWS_EP_ROLE_ARN"
    assume_aws_role "$AWS_EP_ROLE_ARN" "$AWS_EP_SESSION_DURATION" "$AWS_EP_EXTERNAL_ID" "aws sts assume-role failed for endpoint role"
}

# squid-calamari reads its secrets from a 0600 file in the scratch / work directory that the kubeconfig names
# (SQUID_KUBE_CREDENTIAL_FILE), so they never pass through a process's arguments, the kubeconfig or kubectl's
# environment: printf is a shell builtin and base64 reads stdin. Its arguments are names, regions and ARNs.
write_kube_credential_file() {
    local var names=(AWS_ACCESS_KEY_ID AWS_SECRET_ACCESS_KEY AWS_SESSION_TOKEN)
    # The same credentials the AWS CLI path hands `aws eks get-token`: the web identity pair only for an OIDC account.
    if [ -n "${AWS_WEB_IDENTITY_TOKEN_FILE:-}" ]; then names+=(AWS_WEB_IDENTITY_TOKEN_FILE AWS_ROLE_ARN); fi
    KUBE_CREDENTIAL_FILE="$(mktemp "$SCRATCH_DIR/kube-cred-XXXXXX")"
    for var in "${names[@]}" ${AWS_ROLE_SECRET_VARS[@]+"${AWS_ROLE_SECRET_VARS[@]}"}; do
        if [ -n "${!var:-}" ]; then printf '%s=%s\n' "$var" "$(printf '%s' "${!var}" | base64 | tr -d '\n')" >> "$KUBE_CREDENTIAL_FILE"; fi
    done
}

# Secrets never ride on a command line: `ps` and /proc/<pid>/cmdline show every argument of a running process to every
# other process on the host. kubectl is given a placeholder where a secret belongs and writes the kubeconfig exactly as
# before; the secret is then written over the placeholder in the 0600 kubeconfig with shell builtins only (no external
# process sees it). The result is the same kubeconfig, the secret as a double-quoted YAML scalar.
KUBECONFIG_SECRET_VALUES=()

# Sets YAML_QUOTED to $1 as a double-quoted YAML (and JSON) scalar.
yaml_double_quote() {
    local v="$1" i c patsub=0
    # Bash 5.2 reads an unquoted & (and a backslash before it) in a replacement as "the matched text": switch that off here.
    if shopt -q patsub_replacement 2>/dev/null; then patsub=1; shopt -u patsub_replacement; fi
    v="${v//\\/\\\\}"
    v="${v//\"/\\\"}"
    v="${v//$'\n'/\\n}"
    v="${v//$'\r'/\\r}"
    v="${v//$'\t'/\\t}"
    case "$v" in
        *[[:cntrl:]]*)
            for i in {1..31} 127; do
                printf -v c "\\x$(printf '%02x' "$i")"
                v="${v//"$c"/\\u$(printf '%04X' "$i")}"
            done
            ;;
    esac
    YAML_QUOTED="\"$v\""
    if [ "$patsub" = 1 ]; then shopt -s patsub_replacement; fi
}

# Sets SECRET_ARG to the argument for kubectl: $1 is its fixed part (--token=), $2 the secret, which is kept for
# apply_kubeconfig_secrets and replaced by a placeholder. An empty secret is not a secret: it stays as it was.
defer_kubeconfig_secret() {
    if [ -z "$2" ]; then SECRET_ARG="$1"; return 0; fi
    KUBECONFIG_SECRET_VALUES+=("$2")
    SECRET_ARG="$1__SQUID_SECRET_${#KUBECONFIG_SECRET_VALUES[@]}__"
}

apply_kubeconfig_secrets() {
    local i placeholder content before
    for ((i = 1; i <= ${#KUBECONFIG_SECRET_VALUES[@]}; i++)); do
        placeholder="__SQUID_SECRET_${i}__"
        content="$(<"$KUBECONFIG_PATH")"
        case "$content" in
            *"$placeholder"*) ;;
            *) echo "ERROR: kubectl did not write the credentials into the kubeconfig" >&2; exit 1 ;;
        esac
        before="${content%%"$placeholder"*}"
        yaml_double_quote "${KUBECONFIG_SECRET_VALUES[$((i - 1))]}"
        printf '%s\n' "$before$YAML_QUOTED${content#*"$placeholder"}" > "$KUBECONFIG_PATH"
    done
    KUBECONFIG_SECRET_VALUES=()
}

# The kubeconfig carries what the token plugin needs (--exec-env), so kubectl authenticates the same way
# whether it runs inside this script or in a separate (non-shell) user-script process that never sees this
# script's environment. Extra arguments are for `aws eks get-token`.
set_aws_exec_credentials() {
    assume_endpoint_role_if_configured
    AWS_EXEC_ENV=()
    if [ -n "$KUBE_CREDENTIAL_PLUGIN" ]; then
        write_kube_credential_file
        AWS_EXEC_ENV+=("--exec-env=SQUID_KUBE_CREDENTIAL_FILE=$KUBE_CREDENTIAL_FILE")
        AWS_PLUGIN_ARGS=("--provider=aws-eks" "--cluster-name=$AWS_CLUSTER_NAME" "--region=$AWS_REGION" ${AWS_ROLE_CHAIN[@]+"${AWS_ROLE_CHAIN[@]}"})
        AWS_EXEC_COMMAND=("--exec-command=$KUBE_CREDENTIAL_PLUGIN" "--exec-arg=kube-credential")
        for arg in "${AWS_PLUGIN_ARGS[@]}"; do AWS_EXEC_COMMAND+=("--exec-arg=$arg"); done
        echo "  EKS token:   signed by Squid ($KUBE_CREDENTIAL_PLUGIN kube-credential)"
    else
        if [ -n "${AWS_ACCESS_KEY_ID:-}" ]; then
            defer_kubeconfig_secret "--exec-env=AWS_ACCESS_KEY_ID=" "$AWS_ACCESS_KEY_ID"; AWS_EXEC_ENV+=("$SECRET_ARG")
            defer_kubeconfig_secret "--exec-env=AWS_SECRET_ACCESS_KEY=" "${AWS_SECRET_ACCESS_KEY:-}"; AWS_EXEC_ENV+=("$SECRET_ARG")
            defer_kubeconfig_secret "--exec-env=AWS_SESSION_TOKEN=" "${AWS_SESSION_TOKEN:-}"; AWS_EXEC_ENV+=("$SECRET_ARG")
        fi
        if [ -n "${AWS_WEB_IDENTITY_TOKEN_FILE:-}" ]; then
            AWS_EXEC_ENV+=("--exec-env=AWS_WEB_IDENTITY_TOKEN_FILE=$AWS_WEB_IDENTITY_TOKEN_FILE" "--exec-env=AWS_ROLE_ARN=${AWS_ROLE_ARN:-}")
        fi
        AWS_EXEC_COMMAND=(--exec-command=aws --exec-arg=eks --exec-arg=get-token --exec-arg="--cluster-name" --exec-arg="$AWS_CLUSTER_NAME" --exec-arg="--region" --exec-arg="$AWS_REGION" "$@")
    fi
    "$KUBECTL_EXE" config set-credentials "$USER_NAME" \
        --exec-api-version=client.authentication.k8s.io/v1beta1 \
        "${AWS_EXEC_COMMAND[@]}" \
        ${AWS_EXEC_ENV[@]+"${AWS_EXEC_ENV[@]}"} \
        || { echo "ERROR: kubectl config set-credentials failed" >&2; exit 1; }
    apply_kubeconfig_secrets
    AWS_EXEC_CONFIGURED="true"
}

# Set credentials based on account type
case "$ACCOUNT_TYPE" in
    "Token")
        CRED_FILE="$(mktemp "$SCRATCH_DIR/cred-token-XXXXXX")"
        b64d '{{Token}}' > "$CRED_FILE"
        TOKEN="$(cat "$CRED_FILE")"
        require_input "$TOKEN" "the token of $AUTH_IDENTITY is empty. Edit the account and paste a valid bearer (service account) token."
        defer_kubeconfig_secret --token= "$TOKEN"
        "$KUBECTL_EXE" config set-credentials "$USER_NAME" "$SECRET_ARG" \
            || { echo "ERROR: kubectl config set-credentials failed" >&2; exit 1; }
        apply_kubeconfig_secrets
        ;;
    "UsernamePassword")
        CRED_FILE="$(mktemp "$SCRATCH_DIR/cred-pass-XXXXXX")"
        b64d '{{Password}}' > "$CRED_FILE"
        AUTH_USERNAME="$(b64d '{{Username}}')"
        AUTH_PASSWORD="$(cat "$CRED_FILE")"
        require_input "$AUTH_USERNAME" "the username of $AUTH_IDENTITY is empty. Edit the account and enter the username."
        require_input "$AUTH_PASSWORD" "the password of $AUTH_IDENTITY is empty. Edit the account and enter the password."
        defer_kubeconfig_secret --password= "$AUTH_PASSWORD"
        "$KUBECTL_EXE" config set-credentials "$USER_NAME" --username="$AUTH_USERNAME" "$SECRET_ARG" \
            || { echo "ERROR: kubectl config set-credentials failed" >&2; exit 1; }
        apply_kubeconfig_secrets
        ;;
    "ClientCertificate")
        CLIENT_CERT="$(b64d '{{ClientCertificateData}}')"
        CLIENT_KEY="$(b64d '{{ClientCertificateKeyData}}')"
        require_input "$CLIENT_CERT" "the client certificate of $AUTH_IDENTITY is empty. Select a client certificate that contains the certificate PEM."
        require_input "$CLIENT_KEY" "the client certificate of $AUTH_IDENTITY has no private key. Upload the certificate together with its private key (PEM with key, or PFX with its password)."
        CLIENT_CERT_PATH="$(mktemp "$SCRATCH_DIR/client-cert-XXXXXX")"
        CLIENT_KEY_PATH="$(mktemp "$SCRATCH_DIR/client-key-XXXXXX")"
        echo "$CLIENT_CERT" > "$CLIENT_CERT_PATH"
        echo "$CLIENT_KEY" > "$CLIENT_KEY_PATH"
        "$KUBECTL_EXE" config set-credentials "$USER_NAME" --client-certificate="$CLIENT_CERT_PATH" --client-key="$CLIENT_KEY_PATH" \
            || { echo "ERROR: kubectl config set-credentials failed" >&2; exit 1; }
        ;;
    "AmazonWebServicesAccount")
        require_aws_cluster
        require_aws_static_keys
        set_aws_exec_credentials
        ;;
    "AmazonWebServicesRoleAccount")
        require_aws_cluster
        AWS_ROLE_ARN="$(b64d '{{AwsAssumeRoleArn}}')"
        require_input "$AWS_ROLE_ARN" "the role ARN of $AUTH_IDENTITY is empty. Edit the AWS role account and enter the ARN of the role to assume."
        AWS_SESSION_DURATION="$(b64d '{{AwsAssumeRoleSessionDuration}}')"
        AWS_EXTERNAL_ID="$(b64d '{{AwsAssumeRoleExternalId}}')"
        require_aws_static_keys
        assume_aws_role "$AWS_ROLE_ARN" "$AWS_SESSION_DURATION" "$AWS_EXTERNAL_ID" "aws sts assume-role failed"
        set_aws_exec_credentials
        ;;
    "AmazonWebServicesOidcAccount")
        require_aws_cluster
        AWS_ROLE_ARN="$(b64d '{{AwsRoleArn}}')"
        require_input "$AWS_ROLE_ARN" "the role ARN of $AUTH_IDENTITY is empty. Edit the AWS OIDC account and enter the ARN of the role to assume."
        AWS_WEB_IDENTITY_FILE="$(mktemp "$SCRATCH_DIR/aws-token-XXXXXX")"
        b64d '{{AwsWebIdentityToken}}' > "$AWS_WEB_IDENTITY_FILE"
        if [ ! -s "$AWS_WEB_IDENTITY_FILE" ]; then
            fail_connect "the web identity token of $AUTH_IDENTITY is empty. Edit the AWS OIDC account and provide the OIDC token."
        fi
        export AWS_WEB_IDENTITY_TOKEN_FILE="$AWS_WEB_IDENTITY_FILE"
        export AWS_ROLE_ARN="$AWS_ROLE_ARN"
        set_aws_exec_credentials --exec-arg="--role-arn" --exec-arg="$AWS_ROLE_ARN"
        ;;
    "AwsEc2InstanceRole")
        require_aws_cluster
        set_aws_exec_credentials
        ;;
    "AzureServicePrincipal")
        get_aks_credentials_natively spn AZURE_CLIENT_SECRET '{{AzureKey}}'
        if [ -z "$AKS_SIGNED_IN_NATIVELY" ]; then
            require_azure_login
            AZURE_CONFIG_DIR="$(mktemp -d "$SCRATCH_DIR/azure-cli-XXXXXX")"
            export AZURE_CONFIG_DIR
            CRED_FILE="$(mktemp "$SCRATCH_DIR/cred-azure-XXXXXX")"
            b64d '{{AzureKey}}' > "$CRED_FILE"
            if [ ! -s "$CRED_FILE" ]; then
                fail_connect "the client secret of $AUTH_IDENTITY is empty. Edit the Azure account and enter the client secret."
            fi
            # Known exposure: `az login` accepts the client secret / federated token only as an argument (-p, --federated-token);
            # it has no environment, file or stdin form (Microsoft Learn: "Sign in with Azure CLI using a service principal").
            # While it runs, the secret is in its command line. A server that ships squid-calamari never gets here: it signs
            # in natively (get_aks_credentials_natively) with the secret in a 0600 file.
            az login --service-principal \
                -u "$AZURE_CLIENT_ID" -p "$(cat "$CRED_FILE")" --tenant "$AZURE_TENANT_ID" \
                || { echo "ERROR: az login failed" >&2; exit 1; }
            get_aks_credentials
        fi
        ;;
    "AzureOidc")
        get_aks_credentials_natively workloadidentity AZURE_FEDERATED_TOKEN '{{AzureOidcToken}}'
        if [ -z "$AKS_SIGNED_IN_NATIVELY" ]; then
            require_azure_login
            AZURE_CONFIG_DIR="$(mktemp -d "$SCRATCH_DIR/azure-cli-XXXXXX")"
            export AZURE_CONFIG_DIR
            AZURE_OIDC_TOKEN="$(b64d '{{AzureOidcToken}}')"
            require_input "$AZURE_OIDC_TOKEN" "the federated (OIDC) token of $AUTH_IDENTITY is empty. Edit the Azure OIDC account and provide the token."
            # Known exposure: `az login` accepts the client secret / federated token only as an argument (-p, --federated-token);
            # it has no environment, file or stdin form (Microsoft Learn: "Sign in with Azure CLI using a service principal").
            # While it runs, the secret is in its command line. A server that ships squid-calamari never gets here: it signs
            # in natively (get_aks_credentials_natively) with the secret in a 0600 file.
            az login --service-principal --federated-token "$AZURE_OIDC_TOKEN" \
                -u "$AZURE_CLIENT_ID" --tenant "$AZURE_TENANT_ID" \
                || { echo "ERROR: az login (OIDC) failed" >&2; exit 1; }
            get_aks_credentials
        fi
        ;;
    "GoogleCloudAccount")
        GKE_CLUSTER="$(b64d '{{GkeClusterName}}')"
        GKE_PROJECT="$(b64d '{{GkeProject}}')"
        GKE_ZONE="$(b64d '{{GkeZone}}')"
        GKE_REGION="$(b64d '{{GkeRegion}}')"
        require_input "$GKE_CLUSTER" "the GKE cluster name is empty. Edit the target and enter the GKE cluster name."
        require_input "$GKE_PROJECT" "the GKE project is empty. Edit the target and enter the Google Cloud project ID of the cluster."
        require_input "$GKE_ZONE$GKE_REGION" "neither a GKE zone nor a region is set. Edit the target and enter the zone (zonal cluster) or region (regional cluster)."
        get_gke_credentials_natively
        if [ -z "$GKE_SIGNED_IN_NATIVELY" ]; then
            command -v gcloud >/dev/null 2>&1 || fail_connect "the Google Cloud CLI (gcloud) is not installed on the Squid server, and $AUTH_IDENTITY needs it to sign in to Google Cloud. Install the Google Cloud CLI on the server."
            command -v gke-gcloud-auth-plugin >/dev/null 2>&1 || fail_connect "gke-gcloud-auth-plugin is not installed on the Squid server, and kubectl needs it to authenticate to GKE. Install it with 'gcloud components install gke-gcloud-auth-plugin' (or the google-cloud-cli-gke-gcloud-auth-plugin package)."
            GKE_KEY_FILE="$(mktemp "$SCRATCH_DIR/gcp-key-XXXXXX")"
            b64d '{{GcpJsonKey}}' > "$GKE_KEY_FILE"
            if [ ! -s "$GKE_KEY_FILE" ]; then
                fail_connect "the JSON key of $AUTH_IDENTITY is empty. Edit the Google Cloud account and upload the service account JSON key."
            fi
            # A gcloud configuration of its own per run, like AZURE_CONFIG_DIR: no shared or leftover sign-in.
            GCLOUD_CONFIG_DIR="$(mktemp -d "$SCRATCH_DIR/gcloud-XXXXXX")"
            export CLOUDSDK_CONFIG="$GCLOUD_CONFIG_DIR"
            gcloud auth activate-service-account --key-file="$GKE_KEY_FILE" \
                || { echo "ERROR: gcloud auth failed" >&2; exit 1; }
            rm -f "$GKE_KEY_FILE"
            GKE_LOC_FLAG=""
            if [ -n "$GKE_ZONE" ]; then GKE_LOC_FLAG="--zone=$GKE_ZONE"; fi
            if [ -n "$GKE_REGION" ]; then GKE_LOC_FLAG="--region=$GKE_REGION"; fi
            GKE_INTERNAL="$(b64d '{{GkeUseClusterInternalIp}}')"
            GKE_CMD=(gcloud container clusters get-credentials "$GKE_CLUSTER" $GKE_LOC_FLAG --project="$GKE_PROJECT")
            if [ "$GKE_INTERNAL" = "True" ]; then GKE_CMD+=("--internal-ip"); fi
            export KUBECONFIG="$KUBECONFIG_PATH"
            "${GKE_CMD[@]}" || { echo "ERROR: gcloud get-credentials failed" >&2; exit 1; }
        fi
        ;;
    "PodServiceAccount")
        POD_SA_DIR="$(b64d '{{PodServiceAccountDirectory}}')"
        if { [ -d "$POD_SA_DIR" ] && [ ! -x "$POD_SA_DIR" ]; } || { [ -e "$POD_SA_DIR/token" ] && [ ! -r "$POD_SA_DIR/token" ]; }; then
            POD_SA_WHO="$(id -un 2>/dev/null || echo unknown) (uid $(id -u), gid $(id -g))"
            POD_SA_SEEN="$(ls -ldL "$POD_SA_DIR" "$POD_SA_DIR/token" 2>&1 | tr '\n' ';' || true)"
            fail_connect "the target uses the Pod Service Account, but this script runs as $POD_SA_WHO and cannot read $POD_SA_DIR/token [$POD_SA_SEEN]. The Squid server pod's securityContext (runAsUser or fsGroup) mounts the token readable only by that user or group. Remove runAsUser and fsGroup from the Squid server pod, set ScriptEnvironment:RunAsRunnerUser=false on the server, or select an account on the target instead."
        fi
        if [ ! -f "$POD_SA_DIR/token" ]; then
            fail_connect "the target uses the Pod Service Account, but $POD_SA_DIR/token does not exist, so Squid is not running in a Kubernetes pod with a mounted service account. Run Squid inside the cluster, or select an account on the target instead."
        fi
        if [ ! -s "$POD_SA_DIR/token" ]; then
            fail_connect "the target uses the Pod Service Account, but $POD_SA_DIR/token is empty."
        fi
        "$KUBECTL_EXE" config set "users.$USER_NAME.tokenFile" "$POD_SA_DIR/token" \
            || { echo "ERROR: kubectl config set-credentials failed" >&2; exit 1; }
        if [ -z "$CLUSTER_CERTIFICATE" ] && [ "$SKIP_TLS" != "True" ] && [ -f "$POD_SA_DIR/ca.crt" ]; then
            "$KUBECTL_EXE" config set-cluster "$CLUSTER_NAME" --certificate-authority="$POD_SA_DIR/ca.crt" \
                || { echo "ERROR: kubectl config set-cluster failed" >&2; exit 1; }
        fi
        ;;
    *)
        fail_connect "the authentication method '$ACCOUNT_TYPE' of $AUTH_IDENTITY cannot be used for a Kubernetes target. Use a Token, Username/Password, Client Certificate, AWS, Azure or Google Cloud account, or the Pod Service Account."
        ;;
esac

# --- Proxy configuration ---
PROXY_HOST="$(b64d '{{ProxyHost}}')"
PROXY_PORT="$(b64d '{{ProxyPort}}')"
PROXY_USER="$(b64d '{{ProxyUsername}}')"
PROXY_PASS="$(b64d '{{ProxyPassword}}')"
if [ -n "$PROXY_HOST" ]; then
    if [ -n "$PROXY_USER" ]; then
        export HTTPS_PROXY="http://${PROXY_USER}:${PROXY_PASS}@${PROXY_HOST}:${PROXY_PORT}"
    else
        export HTTPS_PROXY="http://${PROXY_HOST}:${PROXY_PORT}"
    fi
    export HTTP_PROXY="$HTTPS_PROXY"
    export NO_PROXY="localhost,127.0.0.1"
fi

# Set context and use it. For AKS / GKE keep the context the cloud CLI wrote (its user holds the
# credentials) and only set the namespace; a context of our own would point at a user without any.
if [ -n "$CLOUD_KUBECONFIG" ]; then
    "$KUBECTL_EXE" config set-context --current --namespace="$NAMESPACE" \
        || { echo "ERROR: kubectl config set-context failed" >&2; exit 1; }
else
    "$KUBECTL_EXE" config set-context "$CONTEXT_NAME" --cluster="$CLUSTER_NAME" --user="$USER_NAME" --namespace="$NAMESPACE" \
        || { echo "ERROR: kubectl config set-context failed" >&2; exit 1; }
    "$KUBECTL_EXE" config use-context "$CONTEXT_NAME" \
        || { echo "ERROR: kubectl config use-context failed" >&2; exit 1; }
fi

# Create namespace if it doesn't exist
if [ "$NAMESPACE" != "default" ] && [ -n "$NAMESPACE" ]; then
    "$KUBECTL_EXE" get namespace -o name 2>/dev/null | grep -qx "namespace/$NAMESPACE" || \
        "$KUBECTL_EXE" create namespace "$NAMESPACE" || echo "Warning: Failed to create namespace $NAMESPACE, it may already exist"
fi
# <<< shared kubectl context

# --- Execute user script ---
{{UserScript}}
