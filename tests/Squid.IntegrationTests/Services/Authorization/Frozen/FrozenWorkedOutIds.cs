using System.Reflection;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Requests.Deployments.Variable;

namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary>
/// Some messages declare an id they work out from other properties: the project of a variable set is its owner id when the owner is a project.
/// Those are filled in here the way a client does. A new one fails until it is added, so no declared id is ever left out unnoticed.
/// </summary>
public static class FrozenWorkedOutIds
{
    private static readonly Dictionary<Type, Action<object, ResourceKind, int>> FillIn = new()
    {
        [typeof(GetVariableSetsRequest)] = (message, kind, id) => { var request = (GetVariableSetsRequest)message; (request.OwnerType, request.OwnerId) = (OwnerOf(kind), id); },
        [typeof(ListVariableSetsRequest)] = (message, kind, id) => { var request = (ListVariableSetsRequest)message; (request.OwnerType, request.OwnerId) = (OwnerOf(kind), id); },
        [typeof(CreateVariableSetCommand)] = (message, kind, id) => { var command = (CreateVariableSetCommand)message; (command.OwnerType, command.OwnerId) = (OwnerOf(kind), id); },
        [typeof(UpdateVariableSetCommand)] = (message, kind, id) => { var command = (UpdateVariableSetCommand)message; (command.OwnerType, command.OwnerId) = (OwnerOf(kind), id); },
        [typeof(EndpointResourceReference)] = (model, kind, id) => { var reference = (EndpointResourceReference)model; (reference.Type, reference.ResourceId) = (kind == ResourceKind.Certificate ? EndpointResourceType.ClientCertificate : EndpointResourceType.AuthenticationAccount, id); },
        [typeof(SaveMachinePolicyCommand)] = (message, _, id) => ((SaveMachinePolicyCommand)message).MachinePolicy.Id = id
    };

    /// <summary>Fills in the first of <paramref name="workedOut"/> that has an id; the others share its properties, so only one can be named at a time.</summary>
    public static void Fill(object instance, List<(PropertyInfo Property, ResourceKind Kind)> workedOut, Func<ResourceKind, int[]> ids)
    {
        foreach (var (property, kind) in workedOut)
        {
            if (ids(kind) is not { Length: > 0 } wanted) continue;

            if (FillIn.TryGetValue(instance.GetType(), out var fill)) fill(instance, kind, wanted[0]);

            property.GetValue(instance).ShouldBe(wanted[0], $"say in {nameof(FrozenWorkedOutIds)} how a client fills in {instance.GetType().Name}.{property.Name}");

            return;
        }
    }

    private static VariableSetOwnerType OwnerOf(ResourceKind kind) => kind switch
    {
        ResourceKind.Project => VariableSetOwnerType.Project,
        ResourceKind.Environment => VariableSetOwnerType.Environment,
        ResourceKind.LibraryVariableSet => VariableSetOwnerType.LibraryVariableSet,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown variable set owner")
    };
}
