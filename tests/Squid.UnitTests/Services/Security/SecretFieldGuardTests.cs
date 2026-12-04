using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mediator.Net.Contracts;
using Squid.Message.Attributes;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Commands.Machine;
using Squid.Message.Commands.OctopusImport;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Commands.Plans;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Requests.Account;
using Squid.Message.Requests.OctopusImport;

namespace Squid.UnitTests.Services.Security;

/// <summary>
/// Every value a Mediator message or its response carries that is named like a secret is marked <see cref="SecretFieldAttribute"/> or
/// <see cref="SecretWhenAttribute"/>: that mark is what leaves it out of the Mediator log, an idempotency record and a plan diff, and what the
/// OpenAPI documents (<c>x-squid-secret</c>). A secret-named property added anywhere a message reaches, on any branch, fails here unless it is
/// marked or listed in <see cref="AllowList"/> with a reason.
/// </summary>
public class SecretFieldGuardTests
{
    // A property whose name ENDS in a secret noun (optionally followed by "NewValue"): ProxyPassword, PasswordNewValue, InlineGatewayToken,
    // Secrets, CertificateData, Credentials. Anchoring at the end keeps out what only describes a secret: PasswordHasValue, ApiKeyId,
    // ApiKeyHint, TokenExpiry, SecretsWithheld, ClearCredentialFields, IdempotencyKeyRequired.
    private static readonly Regex SecretName = new("(Password|Passphrase|Secrets?|SecretKey|Token|Jwt|PrivateKey|PrivateKeyFile|ApiKey|JsonKey|CertificateData|CertificateKeyData|Pfx|Credentials?|ConnectionString)(NewValue)?$", RegexOptions.Compiled);

    // Secret-named properties that are deliberately NOT marked: "Type.Property" → why.
    private static readonly Dictionary<string, string> AllowList = new()
    {
        ["DeploymentAccountDto.Credentials"] = "a summary of the stored credentials (PasswordHasValue, TokenHasValue …, plus non-secret fields such as the username): it never holds a secret value"
    };

    private static readonly Assembly MessageAssembly = typeof(SecretFieldAttribute).Assembly;

    [Fact]
    public void TheScan_SeesTheMessagesAndTheirModels()
    {
        Reachable().Count.ShouldBeGreaterThan(500, "the scan must walk every ICommand, IRequest and IResponse in Squid.Message and the models they reach");
        SecretNamed().Count().ShouldBeGreaterThan(20);
    }

    [Fact]
    public void EverySecretNamedValue_OfAMessageOrItsResponse_IsMarked()
    {
        var unmarked = SecretNamed().Where(p => !IsMarked(p)).Select(Name).Where(n => !AllowList.ContainsKey(n)).Distinct().OrderBy(n => n).ToList();

        unmarked.ShouldBeEmpty("mark each with [SecretField] (or [SecretWhen] when only some objects hold a secret), or allow-list it with the reason it holds no secret");
    }

    [Fact]
    public void EveryAllowListEntry_StillExists_AndIsStillUnmarked()
    {
        var unmarked = SecretNamed().Where(p => !IsMarked(p)).Select(Name).ToHashSet();

        AllowList.Keys.Where(k => !unmarked.Contains(k)).ShouldBeEmpty("an allow-list entry for a property that is gone or now marked is stale: remove it");
    }

    [Theory]
    [InlineData("ProxyPassword", true)]
    [InlineData("PasswordNewValue", true)]
    [InlineData("InlineGatewayToken", true)]
    [InlineData("Secrets", true)]
    [InlineData("SecretKey", true)]
    [InlineData("CertificateData", true)]
    [InlineData("Credentials", true)]
    [InlineData("PrivateKeyPassphrase", true)]
    [InlineData("ConnectionString", true)]
    [InlineData("PasswordHasValue", false)]
    [InlineData("SecretHasValue", false)]
    [InlineData("ApiKeyId", false)]
    [InlineData("ApiKeyHint", false)]
    [InlineData("MaskedKey", false)]
    [InlineData("TokenExpiry", false)]
    [InlineData("SecretsWithheld", false)]
    [InlineData("ClearCredentialFields", false)]
    [InlineData("IdempotencyKeyRequired", false)]
    [InlineData("MaxTokens", false)]
    [InlineData("SessionKey", false)]
    public void TheNameList_MatchesSecretsOnly(string name, bool matches)
    {
        SecretName.IsMatch(name).ShouldBe(matches);
    }

    [Fact]
    public void AFlag_IsNeverASecret_WhateverItsName()
    {
        SecretName.IsMatch(nameof(LoginResponseData.MustChangePassword)).ShouldBeTrue();
        SecretNamed().Select(Name).ShouldNotContain($"{nameof(LoginResponseData)}.{nameof(LoginResponseData.MustChangePassword)}");
    }

    [Theory]
    [InlineData(typeof(CreateCertificateCommand), nameof(CreateCertificateCommand.Password))]
    [InlineData(typeof(CreateCertificateCommand), nameof(CreateCertificateCommand.CertificateData))]
    [InlineData(typeof(ReplaceCertificateCommand), nameof(ReplaceCertificateCommand.Password))]
    [InlineData(typeof(ReplaceCertificateCommand), nameof(ReplaceCertificateCommand.CertificateData))]
    [InlineData(typeof(CreateExternalFeedCommand), nameof(CreateExternalFeedCommand.Password))]
    [InlineData(typeof(UpdateExternalFeedCommand), nameof(UpdateExternalFeedCommand.PasswordNewValue))]
    [InlineData(typeof(CreatePackageStoreCommand), nameof(CreatePackageStoreCommand.Secrets))]
    [InlineData(typeof(UpdatePackageStoreCommand), nameof(UpdatePackageStoreCommand.Secrets))]
    [InlineData(typeof(TestPackageStoreSettingsCommand), nameof(TestPackageStoreSettingsCommand.Secrets))]
    [InlineData(typeof(CreateDeploymentAccountCommand), nameof(CreateDeploymentAccountCommand.Credentials))]
    [InlineData(typeof(UpdateDeploymentAccountCommand), nameof(UpdateDeploymentAccountCommand.Credentials))]
    [InlineData(typeof(TestDeploymentAccountCommand), nameof(TestDeploymentAccountCommand.Credentials))]
    [InlineData(typeof(TestSavedDeploymentAccountCommand), nameof(TestSavedDeploymentAccountCommand.Credentials))]
    [InlineData(typeof(UpdateMachineCommand), nameof(UpdateMachineCommand.ProxyPassword))]
    [InlineData(typeof(UpdateMachineCommand), nameof(UpdateMachineCommand.InlineGatewayToken))]
    [InlineData(typeof(UpdateMachineCommand), nameof(UpdateMachineCommand.InlineHooksToken))]
    [InlineData(typeof(CreateUserCommand), nameof(CreateUserCommand.Password))]
    [InlineData(typeof(ChangePasswordCommand), nameof(ChangePasswordCommand.CurrentPassword))]
    [InlineData(typeof(ChangePasswordCommand), nameof(ChangePasswordCommand.NewPassword))]
    [InlineData(typeof(LoginRequest), nameof(LoginRequest.Password))]
    [InlineData(typeof(ApplyPlanCommand), nameof(ApplyPlanCommand.Token))]
    [InlineData(typeof(ConnectOctopusImportCommand), nameof(ConnectOctopusImportCommand.ApiKey))]
    [InlineData(typeof(ProbeOctopusServerCommand), nameof(ProbeOctopusServerCommand.ApiKey))]
    [InlineData(typeof(FetchOctopusImportHistoryCommand), nameof(FetchOctopusImportHistoryCommand.ApiKey))]
    [InlineData(typeof(ListOctopusServerProjectsRequest), nameof(ListOctopusServerProjectsRequest.ApiKey))]
    [InlineData(typeof(UploadOctopusImportCommand), nameof(UploadOctopusImportCommand.Password))]
    [InlineData(typeof(RegisterSshCommand), nameof(RegisterSshCommand.ProxyPassword))]
    [InlineData(typeof(RegisterOpenClawCommand), nameof(RegisterOpenClawCommand.InlineGatewayToken))]
    [InlineData(typeof(RegisterOpenClawCommand), nameof(RegisterOpenClawCommand.InlineHooksToken))]
    [InlineData(typeof(KubernetesApiEndpointProxyConfig), nameof(KubernetesApiEndpointProxyConfig.Password))]
    public void ASecretInput_IsMarkedSecretField(Type type, string property)
    {
        type.GetProperty(property)!.IsDefined(typeof(SecretFieldAttribute), true).ShouldBeTrue($"{type.Name}.{property}");
    }

    // A registration or an edit of a target carries the same secret as the endpoint it writes, and both are marked alike.
    [Theory]
    [InlineData(typeof(RegisterSshCommand), nameof(RegisterSshCommand.ProxyPassword), typeof(SshEndpointDto))]
    [InlineData(typeof(UpdateMachineCommand), nameof(UpdateMachineCommand.ProxyPassword), typeof(SshEndpointDto))]
    [InlineData(typeof(RegisterOpenClawCommand), nameof(RegisterOpenClawCommand.InlineGatewayToken), typeof(OpenClawEndpointDto))]
    [InlineData(typeof(RegisterOpenClawCommand), nameof(RegisterOpenClawCommand.InlineHooksToken), typeof(OpenClawEndpointDto))]
    [InlineData(typeof(UpdateMachineCommand), nameof(UpdateMachineCommand.InlineGatewayToken), typeof(OpenClawEndpointDto))]
    [InlineData(typeof(UpdateMachineCommand), nameof(UpdateMachineCommand.InlineHooksToken), typeof(OpenClawEndpointDto))]
    public void ASecretInput_IsMarkedAsItsEndpointMarksIt(Type command, string property, Type endpoint)
    {
        endpoint.GetProperty(property)!.IsDefined(typeof(SecretFieldAttribute), true).ShouldBeTrue();
        command.GetProperty(property)!.IsDefined(typeof(SecretFieldAttribute), true).ShouldBeTrue();
    }

    // ── Scan ────────────────────────────────────────────────────────────────

    private static IEnumerable<PropertyInfo> SecretNamed() => Reachable().SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)).Where(p => SecretName.IsMatch(p.Name) && CarriesAValue(p.PropertyType));

    private static HashSet<Type> Reachable()
    {
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>(Roots());

        while (pending.Count > 0)
        {
            var type = pending.Dequeue();

            if (!IsMessageModel(type) || !seen.Add(type)) continue;

            foreach (var next in Neighbours(type)) pending.Enqueue(next);
        }

        return seen;
    }

    private static IEnumerable<Type> Roots() => MessageAssembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && (typeof(ICommand).IsAssignableFrom(t) || typeof(IRequest).IsAssignableFrom(t) || typeof(IResponse).IsAssignableFrom(t)));

    // Property types with their element and generic argument types (a response's Data, a list's items, a dictionary's values), and the base type.
    private static IEnumerable<Type> Neighbours(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.PropertyType).Append(type.BaseType).Where(t => t != null).SelectMany(Unwrapped);

    private static IEnumerable<Type> Unwrapped(Type type)
    {
        if (type.IsArray) return Unwrapped(type.GetElementType()!);

        return type.IsGenericType ? type.GetGenericArguments().SelectMany(Unwrapped).Prepend(type) : [type];
    }

    private static bool IsMessageModel(Type type) => type.IsClass && type.Assembly == MessageAssembly;

    // A flag, a number, an enum, a date or an id carries no secret whatever its name (LoginResponseData.MustChangePassword).
    private static bool CarriesAValue(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        return !underlying.IsValueType || underlying == typeof(JsonElement);
    }

    private static bool IsMarked(PropertyInfo property) => property.IsDefined(typeof(SecretFieldAttribute), true) || property.IsDefined(typeof(SecretWhenAttribute), true);

    private static string Name(PropertyInfo property) => $"{property.DeclaringType!.Name}.{property.Name}";
}
