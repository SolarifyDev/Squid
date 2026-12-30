using System.Linq;
using System.Reflection;
using System.Text.Json;
using Mediator.Net.Contracts;
using Squid.Api.AiAgents;
using Squid.Core.Services.Security;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Services.Security;

/// <summary>
/// Every secret an answer can hold is either masked for an AI agent or explicitly handed to it: the scan walks every <see cref="IResponse"/> of
/// Squid.Message and the models it reaches, writes each secret it finds with the agents' options and checks it never reads back, unless it is
/// <see cref="DeliveredToCallerAttribute"/>. The classification is pinned, so a new secret in an answer is a decision someone made here
/// (masked by default; delivered only when the caller must act on it; revealed to the person when they need it and the agent must not see it).
/// </summary>
public class AgentAnswerSecretsGuardTests
{
    private const string RawSecret = "guard-raw-secret-value";

    private static readonly JsonSerializerOptions Agent = AgentAnswerMaskingFilter.ForAgents(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static readonly Assembly MessageAssembly = typeof(SecretFieldAttribute).Assembly;

    // "Type.Property" → how an AI agent's answer carries it. A target's endpoint is answered as JSON text, masked by the endpoint's own read
    // (EndpointSecretFields.Mask), so its secrets are not typed answer fields and are not listed here.
    private static readonly Dictionary<string, string> Pinned = new()
    {
        ["PlanDto.Token"] = Delivered,
        ["CreateUserApiKeyResponseData.ApiKey"] = Revealed,
        ["CreateApiKeyResponseData.ApiKey"] = Masked,
        ["LoginResponseData.AccessToken"] = Masked,
        ["ChangePasswordResponseData.AccessToken"] = Masked,
        ["LoginResponseData.ChallengeToken"] = Masked,
        ["MfaEnrollmentSetupDto.ManualEntryKey"] = Masked,
        ["MfaEnrollmentSetupDto.OtpAuthUri"] = Masked,
        ["MfaEnrollmentConfirmData.AccessToken"] = Masked,
        ["MfaEnrollmentConfirmData.RecoveryCodes"] = Masked,
        ["RotateRecoveryCodesData.RecoveryCodes"] = Masked,
        ["TentacleInstallScript.Content"] = Masked,
        ["TargetEnrollmentTicketDto.Ticket"] = Delivered,
        ["EnrollmentInstallCommand.Content"] = Delivered,
        ["GenerateKubernetesAgentInstallScriptData.AgentInstallScript"] = Masked,
        ["RevealedSecretDto.Value"] = Masked,
        ["VariableDto.Value"] = Masked,
        ["AppVariableDto.Value"] = Masked,
        ["DeploymentActionPropertyDto.PropertyValue"] = Masked,
        ["AssistantRunnerPairingDto.Code"] = Masked
    };

    private const string Masked = "masked";
    private const string Delivered = "delivered to the caller";
    private const string Revealed = "masked, revealed to the person";

    [Fact]
    public void EverySecretOfAnAnswer_IsClassified_AndThePinIsCurrent()
    {
        var found = AnswerSecrets().ToDictionary(Name, Classify);

        found.Keys.Except(Pinned.Keys).OrderBy(k => k).ShouldBeEmpty("a new secret in an answer: pin how an AI agent's answer carries it (masked unless it must act on it)");
        Pinned.Keys.Except(found.Keys).OrderBy(k => k).ShouldBeEmpty("a pinned secret no answer holds any more: remove it");
        Pinned.Where(p => found[p.Key] != p.Value).Select(p => $"{p.Key}: {found[p.Key]}").ShouldBeEmpty();
    }

    [Fact]
    public void EverySecretOfAnAnswer_NeverReadsBack_ForAnAgent_UnlessDeliveredToIt()
    {
        var leaks = AnswerSecrets().Where(p => !IsDelivered(p) && WrittenForAnAgent(p).Contains(RawSecret)).Select(Name).ToList();
        var lost = AnswerSecrets().Where(p => IsDelivered(p) && !WrittenForAnAgent(p).Contains(RawSecret)).Select(Name).ToList();

        leaks.ShouldBeEmpty("an AI agent's answer would hold these secrets");
        lost.ShouldBeEmpty("an AI agent could not act on these");
    }

    [Fact]
    public void DeliveredToCaller_MarksOnlySecretFields_AndRevealedToPerson_OnlyMaskedTextWithAPlainTextLink()
    {
        var all = MessageAssembly.GetTypes().SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)).ToList();

        all.Where(p => p.IsDefined(typeof(DeliveredToCallerAttribute)) && !p.IsDefined(typeof(SecretFieldAttribute))).Select(Name).ShouldBeEmpty();

        foreach (var property in all.Where(p => p.IsDefined(typeof(RevealedToPersonAttribute))))
        {
            var link = property.DeclaringType!.GetProperty(property.GetCustomAttribute<RevealedToPersonAttribute>()!.LinkProperty);

            (property.PropertyType, property.IsDefined(typeof(SecretFieldAttribute)), property.IsDefined(typeof(DeliveredToCallerAttribute))).ShouldBe((typeof(string), true, false), Name(property));
            link.ShouldNotBeNull(Name(property));
            (link!.PropertyType, link.CanWrite, link.IsDefined(typeof(SecretFieldAttribute))).ShouldBe((typeof(string), true, false), Name(link));
        }
    }

    [Fact]
    public void TheScan_SeesTheAnswers()
    {
        Reachable().Count.ShouldBeGreaterThan(200);
        AnswerSecrets().Count().ShouldBeGreaterThanOrEqualTo(9);
    }

    // ── Writing one secret ──────────────────────────────────────────────────

    // The owner with the secret set (its flag set, its key a secret step property's), written with the agents' options.
    private static string WrittenForAnAgent(PropertyInfo property)
    {
        var owner = Activator.CreateInstance(property.ReflectedType!)!;

        property.SetValue(owner, SampleOf(property.PropertyType));

        if (property.GetCustomAttribute<SecretWhenAttribute>() is { } when) owner.GetType().GetProperty(when.FlagProperty)!.SetValue(owner, true);

        if (property.GetCustomAttribute<SecretWhenKeyAttribute>() is { } byKey) owner.GetType().GetProperty(byKey.KeyProperty)!.SetValue(owner, SecretActionProperties.Keys.First());

        return JsonSerializer.Serialize(owner, owner.GetType(), Agent);
    }

    private static object SampleOf(Type type)
    {
        if (type == typeof(string)) return RawSecret;

        if (type == typeof(JsonElement?) || type == typeof(JsonElement)) return JsonDocument.Parse($"\"{RawSecret}\"").RootElement;

        if (type == typeof(Dictionary<string, string>)) return new Dictionary<string, string> { ["k"] = RawSecret };

        if (type == typeof(List<string>)) return new List<string> { RawSecret };

        throw new InvalidOperationException($"no sample for a secret of type {type.Name}: add one");
    }

    private static string Classify(PropertyInfo property) => IsDelivered(property) ? Delivered : property.IsDefined(typeof(RevealedToPersonAttribute), true) ? Revealed : Masked;

    private static bool IsDelivered(PropertyInfo property) => property.IsDefined(typeof(DeliveredToCallerAttribute), true);

    // ── Scan ────────────────────────────────────────────────────────────────

    private static IEnumerable<PropertyInfo> AnswerSecrets() => Reachable().Where(t => t.GetConstructor(Type.EmptyTypes) != null && !t.IsAbstract).SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)).Where(IsSecretMarked);

    private static bool IsSecretMarked(PropertyInfo property) => property.IsDefined(typeof(SecretFieldAttribute), true) || property.IsDefined(typeof(SecretWhenAttribute), true) || property.IsDefined(typeof(SecretWhenKeyAttribute), true);

    private static HashSet<Type> Reachable()
    {
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>(MessageAssembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IResponse).IsAssignableFrom(t)));

        while (pending.Count > 0)
        {
            var type = pending.Dequeue();

            if (!type.IsClass || type.Assembly != MessageAssembly || !seen.Add(type)) continue;

            foreach (var next in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.PropertyType).Append(type.BaseType).Where(t => t != null).SelectMany(Unwrapped)) pending.Enqueue(next);
        }

        return seen;
    }

    private static IEnumerable<Type> Unwrapped(Type type)
    {
        if (type.IsArray) return Unwrapped(type.GetElementType()!);

        return type.IsGenericType ? type.GetGenericArguments().SelectMany(Unwrapped).Prepend(type) : [type];
    }

    private static string Name(PropertyInfo property) => $"{property.DeclaringType!.Name}.{property.Name}";
}
