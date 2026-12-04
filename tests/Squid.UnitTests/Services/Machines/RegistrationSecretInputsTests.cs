using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Squid.Message.Attributes;
using Squid.Message.Commands.Machine;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Machines;

/// <summary>
/// The registration commands are plannable through their canonical operations, so their secret inputs must be marked as their endpoint types
/// mark them: <see cref="SecretFieldAttribute"/> is what the OpenAPI documents (<c>x-squid-secret</c>), a plan diff and a stored response leave out.
/// </summary>
public class RegistrationSecretInputsTests
{
    private static readonly Regex SecretName = new("^(?!.*Hint$).*(ApiKey|Password|Passphrase|Token|Secret|PrivateKey)", RegexOptions.Compiled);

    private static readonly Type[] Registrations = [typeof(RegisterKubernetesAgentCommand), typeof(RegisterKubernetesApiCommand), typeof(RegisterOpenClawCommand), typeof(RegisterSshCommand), typeof(RegisterTentaclePollingCommand), typeof(RegisterTentacleListeningCommand)];

    [Fact]
    public void EverySecretNamedInputOfARegistration_IsMarkedSecretField()
    {
        var unmarked = Registrations.SelectMany(Reachable).Distinct().SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)).Where(p => p.PropertyType == typeof(string) && SecretName.IsMatch(p.Name) && !p.IsDefined(typeof(SecretFieldAttribute), true)).Select(p => $"{p.DeclaringType!.Name}.{p.Name}").Distinct().ToList();

        unmarked.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(typeof(RegisterSshCommand), nameof(RegisterSshCommand.ProxyPassword), typeof(SshEndpointDto))]
    [InlineData(typeof(RegisterOpenClawCommand), nameof(RegisterOpenClawCommand.InlineGatewayToken), typeof(OpenClawEndpointDto))]
    [InlineData(typeof(RegisterOpenClawCommand), nameof(RegisterOpenClawCommand.InlineHooksToken), typeof(OpenClawEndpointDto))]
    public void ASecretInput_IsMarkedAsItsEndpointMarksIt(Type command, string property, Type endpoint)
    {
        endpoint.GetProperty(property)!.IsDefined(typeof(SecretFieldAttribute), true).ShouldBeTrue();
        command.GetProperty(property)!.IsDefined(typeof(SecretFieldAttribute), true).ShouldBeTrue();
    }

    private static IEnumerable<Type> Reachable(Type root)
    {
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>([root]);

        while (pending.Count > 0)
        {
            var type = pending.Dequeue();

            if (!seen.Add(type)) continue;

            foreach (var next in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => ElementOf(p.PropertyType)).Where(IsMessageModel)) pending.Enqueue(next);
        }

        return seen;
    }

    private static Type ElementOf(Type type) => type.IsGenericType ? type.GetGenericArguments()[0] : type;

    private static bool IsMessageModel(Type type) => type.IsClass && type != typeof(string) && type.Assembly == typeof(SecretFieldAttribute).Assembly;
}
