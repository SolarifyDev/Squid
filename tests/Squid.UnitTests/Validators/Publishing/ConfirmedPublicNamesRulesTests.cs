using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentValidation.Results;
using Squid.Core.Validators.Apps;
using Squid.Core.Validators.Publishing;
using Squid.Message.Attributes;
using Squid.Message.Commands;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Publishing;
using Squid.Message.Enums;

namespace Squid.UnitTests.Validators.Publishing;

/// <summary>The three commands that take a person's word about public values take it by the same rules, and say to the person who approves what it is.</summary>
public class ConfirmedPublicNamesRulesTests
{
    private static readonly string Sha = new('a', 64);

    [Theory]
    [InlineData(null, false, true)]
    [InlineData("", false, true)]
    [InlineData("VITE_KEY", true, true)]
    [InlineData("VITE_KEY,PUBLIC_B", true, true)]
    [InlineData("VITE_KEY", false, false)]
    [InlineData("VITE KEY", true, false)]
    [InlineData("VITE_KEY\n- Approved", true, false)]
    [InlineData("VITE_ключ", true, false)]
    [InlineData("VITE_KEY,", true, false)]
    [InlineData("long", true, false)]
    [InlineData("many", true, false)]
    public void Names_AreNamesOfVariables_AndSayWhichFileTheyWereReadFrom(string given, bool withSha, bool isValid)
    {
        List<string> names = given switch
        {
            null => null,
            "" => [],
            "long" => [new string('A', 201)],
            "many" => Enumerable.Range(0, ConfirmedPublicNamesRules.MaxNames + 1).Select(i => $"A{i}").ToList(),
            _ => [.. given.Split(',')]
        };

        foreach (var result in Validate(names, withSha ? Sha : null)) result.IsValid.ShouldBe(isValid, string.Join("; ", result.Errors.Select(e => e.ErrorMessage)));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    public void AShortSha256_IsRefused(string sha256) => Validate([], sha256).ShouldAllBe(r => !r.IsValid);

    [Fact]
    public void EachCommand_SaysOneSentenceForEachName()
    {
        List<string> names = ["VITE_A", "VITE_B"];

        foreach (var command in new ITakesPersonsDecision[] { new PublishPackageCommand { ConfirmedPublicNames = names }, new PublishAppCommand { ConfirmedPublicNames = names }, new StartAppSetupCommand { ConfirmedPublicNames = names } })
        {
            command.PersonsDecisions.Count.ShouldBe(2);
            command.PersonsDecisions[1].ShouldContain("VITE_B");
        }

        new ITakesPersonsDecision[] { new PublishPackageCommand(), new PublishAppCommand { ConfirmedPublicNames = null }, new StartAppSetupCommand() }.ShouldAllBe(c => c.PersonsDecisions.Count == 0);
    }

    // A plan asks a person only about High risk; a command of a lower one would carry its decision past them.
    [Fact]
    public void EveryCommandWithAPersonsDecision_IsOfHighRisk()
    {
        var commands = typeof(ITakesPersonsDecision).Assembly.GetTypes().Where(t => t.IsClass && t.IsAssignableTo(typeof(ITakesPersonsDecision))).ToList();

        commands.Count.ShouldBe(3);
        commands.ShouldAllBe(c => c.GetCustomAttribute<ChangeRiskAttribute>().Risk == ChangeRisk.High);
    }

    private static ValidationResult[] Validate(List<string> names, string sha256) =>
    [
        new PublishPackageCommandValidator().Validate(new PublishPackageCommand { PackageId = "Acme", Version = "1.0", ConfirmedPublicNames = names, PackageSha256 = sha256 }),
        new PublishAppCommandValidator().Validate(new PublishAppCommand { PackageId = "Acme", Version = "1.0", ConfirmedPublicNames = names, PackageSha256 = sha256 }),
        new StartAppSetupCommandValidator().Validate(new StartAppSetupCommand { PackageId = "Acme", Version = "1.0", ConfirmedPublicNames = names, PackageSha256 = sha256 })
    ];
}
