using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Mediator.Net.Contracts;
using Squid.Core.Services.Messaging;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Messaging;

/// <summary>
/// Guards what every Mediator message declares about itself (<see cref="MessageMetadata"/>): a public summary, and for a command exactly one
/// change-risk tier. A message added without them, on any branch, fails here before it can reach the OpenAPI document or an agent's tool list.
/// </summary>
public class MessageMetadataGuardTests
{
    private static readonly string[] PlaceholderEndings = ["TODO", "TBD", "...", "…", "FIXME", "XXX"];

    // Commands named for one of these act on identity or security: always High.
    private static readonly Regex IdentityName = new("User|Team|Role|ApiKey|ServiceAccount|Space|Password", RegexOptions.Compiled);

    public static TheoryData<string> MessageNames => new(Messages().Select(t => t.Name));

    public static TheoryData<string> CommandNames => new(Messages().Where(IsCommand).Select(t => t.Name));

    public static TheoryData<string> RequestNames => new(Messages().Where(t => !IsCommand(t)).Select(t => t.Name));

    [Fact]
    public void Messages_AreDiscovered()
    {
        Messages().Count(IsCommand).ShouldBeGreaterThan(100, customMessage: "the reflection scan must see every ICommand in Squid.Message");
        Messages().Count(t => !IsCommand(t)).ShouldBeGreaterThan(100, customMessage: "the reflection scan must see every IRequest in Squid.Message");
    }

    [Theory]
    [MemberData(nameof(MessageNames))]
    public void Message_DeclaresAUsableSummary(string messageName)
    {
        var summary = MessageMetadata.SummaryOf(MessageType(messageName));

        summary.ShouldNotBeNullOrWhiteSpace($"{messageName} has no [MessageSummary(\"...\")]: every message describes, in one imperative sentence, what sending it does");
        summary.Length.ShouldBeLessThanOrEqualTo(MessageSummaryAttribute.MaxLength, $"{messageName}: keep the summary to one short sentence");
        summary.IndexOfAny(['\r', '\n']).ShouldBe(-1, $"{messageName}: the summary is a single line");
        summary.ShouldBe(summary.Trim(), $"{messageName}: no leading or trailing whitespace");
        PlaceholderEndings.Any(p => summary.TrimEnd('.').EndsWith(p, StringComparison.OrdinalIgnoreCase)).ShouldBeFalse($"{messageName}: the summary ends in a placeholder");
        summary.ShouldEndWith(".", customMessage: $"{messageName}: the summary is a full sentence");
        char.IsUpper(summary[0]).ShouldBeTrue($"{messageName}: the summary starts with a capital letter");
    }

    // A see-also hint is optional; when declared it is one short line, as an agent reads it next to the operation it describes.
    [Fact]
    public void EverySeeAlsoHint_IsOneShortLine()
    {
        var hints = Messages().Select(t => (t.Name, Hint: MessageMetadata.SeeAlsoOf(t))).Where(h => h.Hint != null).ToList();

        hints.Select(h => h.Name).ShouldContain("CreateDeploymentStepCommand");
        hints.Select(h => h.Name).ShouldContain("UpdateDeploymentStepCommand");
        hints.ShouldAllBe(h => !string.IsNullOrWhiteSpace(h.Hint) && h.Hint.Length <= SeeAlsoAttribute.MaxLength && h.Hint.IndexOfAny(new[] { '\r', '\n' }) == -1);
    }

    [Theory]
    [MemberData(nameof(CommandNames))]
    public void Command_DeclaresExactlyOneRiskTier(string commandName)
    {
        var declared = MessageType(commandName).GetCustomAttributes<ChangeRiskAttribute>(false).ToList();

        declared.Count.ShouldBe(1, $"{commandName} must declare exactly one [ChangeRisk(...)]: Low, Medium or High (when unsure, the higher one)");
        Enum.IsDefined(declared[0].Risk).ShouldBeTrue(commandName);
    }

    [Theory]
    [MemberData(nameof(RequestNames))]
    public void Request_DeclaresNoRiskTier(string requestName)
    {
        MessageMetadata.RiskOf(MessageType(requestName)).ShouldBeNull($"{requestName} is a read: a risk tier belongs only on a command");
    }

    [Fact]
    public void DeleteCommands_AreHighRisk()
    {
        var deletes = Messages().Where(IsCommand).Where(t => t.Name.StartsWith("Delete", StringComparison.Ordinal)).ToList();

        deletes.ShouldNotBeEmpty();
        deletes.Where(t => MessageMetadata.RiskOf(t) != ChangeRisk.High).Select(t => t.Name).ShouldBeEmpty("every Delete* command is High");
    }

    [Fact]
    public void IdentityCommands_AreHighRisk()
    {
        var identity = Messages().Where(IsCommand).Where(t => IdentityName.IsMatch(t.Name)).ToList();

        identity.Count.ShouldBeGreaterThan(20);
        identity.Where(t => MessageMetadata.RiskOf(t) != ChangeRisk.High).Select(t => t.Name).ShouldBeEmpty("every command touching users, teams, roles, API keys, service accounts, spaces or passwords is High");
    }

    private static List<Type> Messages() => typeof(MessageSummaryAttribute).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && (typeof(ICommand).IsAssignableFrom(t) || typeof(IRequest).IsAssignableFrom(t))).ToList();

    private static bool IsCommand(Type type) => typeof(ICommand).IsAssignableFrom(type);

    private static Type MessageType(string name) => Messages().Single(t => t.Name == name);
}
