using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>
/// The variables an app really gets from Squid. The name alone (<see cref="VariableRules.Names"/>) tells what a variable is about, which depends on nothing; who gives it depends on how the app is built.
/// </summary>
internal static class GivenBySquid
{
    public static readonly string[] WhenItBuilds = [PortInspector.Name, "HOSTNAME", "NODE_ENV"];

    /// <summary>In a Dockerfile of its own the project decides the rest, and also about this one when the image sets it. That is known only once it is built.</summary>
    public static readonly string[] ToItsOwnDockerfile = [PortInspector.Name];

    /// <summary>Any other variable of the kind is the person's to give. It stays without the example's value, which is of the developer's own machine, and is not asked for, as the app starts without it.</summary>
    public static void KeepOnly(IEnumerable<PackageVariable> variables, IReadOnlyCollection<string> given)
    {
        foreach (var variable in (variables ?? []).Where(v => v.Kind == PackageVariableKind.Platform && !given.Contains(v.Name))) variable.Kind = PackageVariableKind.Person;
    }
}
