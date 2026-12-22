using System.Linq;
using System.Reflection;
using Squid.Core.Services.Messaging;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Contracts;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Messaging;

/// <summary>
/// Filling the space of a message (<see cref="MessageSpaces"/>), as a plan does with the space it works in: a message's own <c>SpaceId</c>, or
/// the space in its body (a project's, a channel's) for a message that says how (<see cref="ISpaceAssignable"/>). A message whose space a plan
/// cannot fill is evaluated in no space at all, so its resources' space alone decides the AI-agent policy and the same-space checks skip it.
/// </summary>
public class MessageSpacesTests
{
    private static readonly List<Type> SpaceScoped = typeof(ResourceKind).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && typeof(ISpaceScoped).IsAssignableFrom(t)).ToList();

    [Fact]
    public void EverySpaceScopedMessage_CanHaveItsSpaceFilled()
    {
        SpaceScoped.Count.ShouldBeGreaterThan(100, "the scan must see the space-scoped messages");

        SpaceScoped.Where(t => !MessageSpaces.CanAssign(t)).Select(t => t.Name).ShouldBeEmpty("a message whose space sits in its body implements ISpaceAssignable, or a plan leaves it in no space");
    }

    // Every message whose space sits in its body, with that body present: filling the space is what ISpaceScoped then reads.
    [Fact]
    public void EveryMessageWithItsSpaceInItsBody_ReadsTheSpaceItWasFilledWith()
    {
        var assignable = SpaceScoped.Where(t => typeof(ISpaceAssignable).IsAssignableFrom(t)).ToList();

        assignable.Select(t => t.Name).ShouldContain(nameof(CreateProjectCommand));
        assignable.Select(t => t.Name).ShouldContain(nameof(UpdateProjectCommand));

        foreach (var type in assignable)
        {
            var message = WithBody(type, depth: 3);

            MessageSpaces.Assign(message, 7);

            ((ISpaceScoped)message).SpaceId.ShouldBe(7, type.Name);
        }
    }

    [Fact]
    public void AMessagesOwnSpace_IsFilled()
    {
        var command = new CreateEnvironmentCommand();

        MessageSpaces.Assign(command, 7);

        command.SpaceId.ShouldBe(7);
    }

    [Fact]
    public void AMessageWithoutItsBody_IsLeftAsItIs()
    {
        var command = new CreateProjectCommand();

        MessageSpaces.Assign(command, 7);

        command.Project.ShouldBeNull();
        ((ISpaceScoped)command).SpaceId.ShouldBeNull();
    }

    // An instance whose class-typed properties are filled in, down to depth, so a space nested in the body has somewhere to go.
    private static object WithBody(Type type, int depth)
    {
        var instance = Activator.CreateInstance(type)!;

        if (depth == 0) return instance;

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(IsBody))
            property.SetValue(instance, WithBody(property.PropertyType, depth - 1));

        return instance;
    }

    private static bool IsBody(PropertyInfo property) => property.CanWrite && property.PropertyType.IsClass && property.PropertyType != typeof(string) && property.PropertyType.GetConstructor(Type.EmptyTypes) != null && !property.PropertyType.IsGenericType && property.PropertyType.Namespace?.StartsWith("Squid.Message") == true;
}
