using Squid.Message.Contracts;
using Squid.Message.Enums;

namespace Squid.Core.Services.Machines.Enrollment;

/// <summary>The kinds of target a ticket can enroll: the <see cref="IEnrollableRegistration.Style"/> of every registration a ticket can authorize.</summary>
public static class TargetEnrollmentKinds
{
    public static readonly IReadOnlyCollection<CommunicationStyle> All = typeof(IEnrollableRegistration).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && typeof(IEnrollableRegistration).IsAssignableFrom(t)).Select(t => ((IEnrollableRegistration)Activator.CreateInstance(t)).Style).ToHashSet();
}
