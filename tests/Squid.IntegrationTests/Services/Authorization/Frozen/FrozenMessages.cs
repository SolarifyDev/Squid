using System.Collections;
using System.Reflection;
using Mediator.Net.Contracts;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Requests;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Machines;

namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary>One message as one caller could send it: what it acts on is <see cref="Case"/>.</summary>
public sealed record FrozenMessage(Type Type, string Case, Func<object> Create)
{
    public string Name => $"{Type.Name} | {Case}";
}

/// <summary>
/// Every message Squid handles, found by reflection and filled in by looking only at its properties: each id declared with [ResourceScope]
/// gets the id of that kind of resource at the chosen place. A new message is therefore covered, and missing from the frozen files, the
/// moment it is written.
/// </summary>
public static class FrozenMessages
{
    private const int MaxDepth = 6;
    public const int Missing = 987654;

    private static readonly ResourceKind[] KindsOfAnEnvironment = [ResourceKind.Environment, ResourceKind.Deployment, ResourceKind.ServerTask, ResourceKind.Machine, ResourceKind.Interruption, ResourceKind.RunbookRun];
    // Said by the resolver of each kind, the project itself apart.
    private static readonly ResourceKind[] KindsInsideAProject = [.. typeof(IResourceScopeResolver).Assembly.GetTypes().Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IResourceScopeResolver).IsAssignableFrom(type)).Select(type => (IResourceScopeResolver)Activator.CreateInstance(type, [null])).Where(resolver => resolver.IsInsideAProject && resolver.Kind != ResourceKind.Project).Select(resolver => resolver.Kind)];
    private static readonly ResourceKind[] KindsOfASpaceOnly = [ResourceKind.Lifecycle, ResourceKind.DeploymentAccount, ResourceKind.Certificate, ResourceKind.ExternalFeed, ResourceKind.MachinePolicy, ResourceKind.TargetTag, ResourceKind.Team, ResourceKind.ScopedUserRole, ResourceKind.LibraryVariableSet];

    public static readonly IReadOnlyList<Type> Types = typeof(RequiresPermissionAttribute).Assembly.GetTypes()
        .Where(type => type is { IsClass: true, IsAbstract: false } && (typeof(ICommand).IsAssignableFrom(type) || typeof(IRequest).IsAssignableFrom(type)))
        .OrderBy(type => type.Name, StringComparer.Ordinal).ToList();

    public static IEnumerable<FrozenMessage> All() => Types.SelectMany(CasesOf);

    public static IEnumerable<FrozenMessage> CasesOf(Type type)
    {
        var kinds = new HashSet<ResourceKind>();
        var hasList = false;

        Visit(type, 0, (property, kind) =>
        {
            kinds.Add(kind);
            hasList |= IsCollection(property.PropertyType);
        });

        // Keep the original deployment cases and exercise the same messages on a Runbook's own process separately.
        if (typeof(IRunbookProcessScoped).IsAssignableFrom(type))
        {
            kinds.Remove(ResourceKind.Runbook);
            kinds.Remove(ResourceKind.Project);
            return WithResources(type, kinds, hasList).Concat(RunbookProcesses(type)).Concat(AskingForEverything(type));
        }

        return (kinds.Count == 0 ? WithoutResources(type) : WithResources(type, kinds, hasList)).Concat(AskingForEverything(type));
    }

    private static IEnumerable<FrozenMessage> RunbookProcesses(Type type)
    {
        foreach (var place in new[] { FrozenWorld.ShopInTest, FrozenWorld.BillingInProduction, FrozenWorld.OtherSpace })
            yield return new FrozenMessage(type, $"Runbook of {place.Name}", () => Fill(type, FrozenWorld.Main, kind => [place.RunbookResourceId(kind)], runbookProcess: true));
    }

    // Ids a request only narrows its list by. No check looks at them, so the answer itself has to leave out what the caller may not see.
    private static IEnumerable<FrozenMessage> AskingForEverything(Type type)
    {
        if (!typeof(IRequest).IsAssignableFrom(type)) yield break;

        foreach (var property in PropertiesOf(type).Where(property => property.GetCustomAttribute<ResourceScopeExemptAttribute>() != null && KindOf(property) == null && IsCollection(property.PropertyType)))
        {
            var kind = Enum.GetValues<ResourceKind>().Where(kind => property.Name.EndsWith($"{kind}Ids", StringComparison.Ordinal)).MaxBy(kind => kind.ToString().Length);

            yield return new FrozenMessage(type, $"{property.Name} from everywhere", () =>
            {
                var request = Fill(type, FrozenWorld.Main, kind => [FrozenWorld.ShopInTest.IdOf(kind)]);

                property.SetValue(request, IdValue(property.PropertyType, new[] { FrozenWorld.ShopInTest, FrozenWorld.ShopInProduction, FrozenWorld.BillingInProduction, FrozenWorld.OtherSpace }.Select(place => place.IdOf(kind)).Distinct().ToArray()));

                return request;
            });
        }
    }

    /// <summary>Each message about something of Billing beside the same message with an id that does not exist in its place, naming one space, the other and none.</summary>
    public static IEnumerable<(FrozenMessage OfBilling, FrozenMessage OfNothing)> OfBillingAndOfNothing(Type type)
    {
        var kinds = new HashSet<ResourceKind>();
        Visit(type, 0, (_, kind) => kinds.Add(kind));

        foreach (var (space, named) in new (int?, string)[] { (FrozenWorld.Main, "in Main"), (FrozenWorld.Other, "in Other"), (null, "in no space") })
        {
            yield return Pair($"Billing {named}", _ => true, []);

            foreach (var borrowed in kinds.Where(IsOfAProject).Where(_ => kinds.Count(IsOfAProject) > 1)) yield return Pair($"Shop with a {borrowed} of Billing {named}", kind => kind == borrowed, []);

            if (ListsSomethingOfAProject(type)) yield return Pair($"Shop and Billing {named}", _ => true, [FrozenWorld.ShopInTest]);

            (FrozenMessage, FrozenMessage) Pair(string name, Func<ResourceKind, bool> ofBilling, FrozenWorld.Place[] beside) => (With(name, FrozenWorld.BillingInProduction.IdOf, ofBilling, beside), With(name, _ => Missing, ofBilling, beside));

            FrozenMessage With(string name, Func<ResourceKind, int> idOf, Func<ResourceKind, bool> ofBilling, FrozenWorld.Place[] beside) => new(type, name, () =>
                Fill(type, space, kind => [.. beside.Select(place => place.IdOf(kind)), !ofBilling(kind) ? FrozenWorld.ShopInTest.IdOf(kind) : IsOfAProject(kind) ? idOf(kind) : FrozenWorld.BillingInProduction.IdOf(kind)],
                    runbookProcess: ofBilling(ResourceKind.Runbook) || ofBilling(ResourceKind.Project)));
        }
    }

    private static bool IsOfAProject(ResourceKind kind) => kind == ResourceKind.Project || KindsInsideAProject.Contains(kind);

    /// <summary>Whether messages of the type name a project or something inside one.</summary>
    public static bool NamesSomethingOfAProject(Type type) => NamesOneOfAProject(type, _ => true);

    /// <summary>Whether they name several at once.</summary>
    public static bool ListsSomethingOfAProject(Type type) => NamesOneOfAProject(type, property => IsCollection(property.PropertyType));

    private static bool NamesOneOfAProject(Type type, Func<PropertyInfo, bool> matches)
    {
        var found = false;

        Visit(type, 0, (property, kind) => found |= IsOfAProject(kind) && matches(property));

        return found;
    }

    private static IEnumerable<FrozenMessage> WithoutResources(Type type)
    {
        yield return new FrozenMessage(type, "in Main", () => Fill(type, FrozenWorld.Main, _ => []));

        if (!typeof(ISpaceScoped).IsAssignableFrom(type) && !PropertiesOf(type).Any(NamesASpace)) yield break;

        yield return new FrozenMessage(type, "in Other", () => Fill(type, FrozenWorld.Other, _ => []));
        yield return new FrozenMessage(type, "in no space", () => Fill(type, null, _ => []));
    }

    private static IEnumerable<FrozenMessage> WithResources(Type type, HashSet<ResourceKind> kinds, bool hasList)
    {
        yield return new FrozenMessage(type, "naming nothing", () => Fill(type, FrozenWorld.Main, _ => []));
        yield return At(type, FrozenWorld.ShopInTest);

        if (kinds.Overlaps(KindsOfAnEnvironment)) yield return At(type, FrozenWorld.ShopInProduction);
        if (kinds.Any(kind => !KindsOfASpaceOnly.Contains(kind))) yield return At(type, FrozenWorld.BillingInProduction);
        if (kinds.Any(kind => KindsInsideAProject.Contains(kind)) && kinds.Count(kind => !KindsOfASpaceOnly.Contains(kind)) > 1) yield return SomethingOfBilling(type, kinds);
        if (hasList) yield return Both(type, FrozenWorld.ShopInTest, FrozenWorld.BillingInProduction);

        yield return At(type, FrozenWorld.OtherSpace);

        foreach (var message in NamingAnotherKind(type, FrozenWorld.OtherSpace)) yield return message;

        if (kinds.Contains(ResourceKind.Project) || kinds.Overlaps(KindsInsideAProject))
        {
            yield return At(type, FrozenWorld.DeletedProject);
            yield return At(type, FrozenWorld.DeletedInOtherSpace);
        }

        if (hasList) yield return Both(type, FrozenWorld.ShopInTest, FrozenWorld.OtherSpace);

        yield return new FrozenMessage(type, "ids that do not exist", () => Fill(type, FrozenWorld.Main, _ => [Missing]));

        if (kinds.Contains(ResourceKind.Team)) yield return new FrozenMessage(type, "a system team", () => Fill(type, FrozenWorld.Main, kind => [kind == ResourceKind.Team ? FrozenWorld.SystemTeam : FrozenWorld.ShopInTest.IdOf(kind)]));
    }

    private static FrozenMessage At(Type type, FrozenWorld.Place place) => new(type, place.Name, () => Fill(type, FrozenWorld.Main, kind => [place.IdOf(kind)]));

    // Where one property holds the id of one kind or of another, naming the first kind is the usual case and each other kind is one of its own.
    private static IEnumerable<FrozenMessage> NamingAnotherKind(Type type, FrozenWorld.Place place)
    {
        var alternatives = new List<List<ResourceKind>>();

        VisitModels(type, 0, model => alternatives.Add(WorkedOutIdsOf(model).Select(id => id.Kind).ToList()));

        return alternatives.SelectMany(kinds => kinds.Skip(1).Select(named => new FrozenMessage(type, $"{place.Name}, naming a {named}", () => Fill(type, FrozenWorld.Main, kind => kind != named && kinds.Contains(kind) ? [] : [place.IdOf(kind)])))).DistinctBy(message => message.Name);
    }

    private static FrozenMessage Both(Type type, FrozenWorld.Place one, FrozenWorld.Place two) => new(type, $"{one.Name} and {two.Name}", () => Fill(type, FrozenWorld.Main, kind => [one.IdOf(kind), two.IdOf(kind)]));

    // Names a project the caller may use and something that belongs to another: a step of Billing under the process of Shop.
    private static FrozenMessage SomethingOfBilling(Type type, HashSet<ResourceKind> kinds)
    {
        var borrowed = kinds.Where(kind => KindsInsideAProject.Contains(kind)).Max();

        return new FrozenMessage(type, $"Shop in Test with a {borrowed} of Billing", () => Fill(type, FrozenWorld.Main, kind => [(kind == borrowed ? FrozenWorld.BillingInProduction : FrozenWorld.ShopInTest).IdOf(kind)]));
    }

    // ── Filling in ──────────────────────────────────────────────────────────────────────────────

    private static object Fill(Type type, int? spaceId, Func<ResourceKind, int[]> ids, bool runbookProcess = false)
    {
        var deployment = !runbookProcess && typeof(IRunbookProcessScoped).IsAssignableFrom(type);
        var message = Create(type, 0, kind => deployment && kind is ResourceKind.Project or ResourceKind.Runbook ? [] : ids(kind));

        foreach (var property in PropertiesOf(type).Where(NamesASpace)) property.SetValue(message, spaceId ?? 0);

        if (message is ISpaceAssignable assignable) assignable.AssignSpace(spaceId ?? 0);
        else if (message is ISpaceScoped) SetSpace(message, spaceId);
        if (message is IUserScoped scoped) scoped.UserId = FrozenWorld.Colleague;
        if (message is PagedRequest paged) paged.Take = PagedRequest.MaxTake;
        if (message is WaitMachineUpgradeRequest wait) wait.WaitSeconds = 1;   // nothing is upgraded here: every caller let in would wait to the end of its call
        if (message is ListProjectAccessChangesRequest changes) changes.Access = ProjectAccess.Private;
        // Let the HTTP sweep reach the process checks instead of stopping at input validation.
        if (message is CreateRunbookCommand create) create.Runbook.Name = "Maintenance";
        if (message is UpdateDeploymentStepOrderCommand { StepOrders: [var step] }) step.StepOrder = 1;

        return message;
    }

    // SpaceId is an int on most messages and an int? on some; no space is then zero.
    private static void SetSpace(object message, int? spaceId)
    {
        var property = message.GetType().GetProperty(nameof(ISpaceScoped.SpaceId));

        if (property?.SetMethod == null) return;

        property.SetValue(message, property.PropertyType == typeof(int) ? spaceId ?? 0 : spaceId);
    }

    private static object Create(Type type, int depth, Func<ResourceKind, int[]> ids)
    {
        var instance = Activator.CreateInstance(type, nonPublic: true);

        foreach (var property in PropertiesOf(type).Where(property => property.SetMethod != null))
        {
            var value = ValueOf(property, depth, ids);

            if (value != null) property.SetValue(instance, value);
        }

        FrozenWorkedOutIds.Fill(instance, WorkedOutIdsOf(type), ids);

        return instance;
    }

    private static object ValueOf(PropertyInfo property, int depth, Func<ResourceKind, int[]> ids)
    {
        if (KindOf(property) is { } kind) return IdValue(property.PropertyType, ids(kind));

        var model = ModelOf(property.PropertyType);

        if (model == null || !(HoldsIds(model, depth + 1) || HoldsTheSpace(model, depth + 1))) return null;

        return IsCollection(property.PropertyType) ? ListOf(property.PropertyType, model, [Create(model, depth + 1, ids)]) : Create(model, depth + 1, ids);
    }

    private static object IdValue(Type type, int[] ids)
    {
        if (ids.Length == 0) return null;

        return IsCollection(type) ? ListOf(type, ElementOf(type), ids.Cast<object>().ToArray()) : ids[0];
    }

    private static object ListOf(Type type, Type element, object[] items)
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element));

        foreach (var item in items) list!.Add(item);

        if (type.IsAssignableFrom(list!.GetType())) return list;

        if (type.IsArray)
        {
            var array = Array.CreateInstance(element, items.Length);
            list.CopyTo(array, 0);

            return array;
        }

        return Activator.CreateInstance(type.IsInterface ? typeof(HashSet<>).MakeGenericType(element) : type, list);
    }

    // ── Looking at ──────────────────────────────────────────────────────────────────────────────

    private static bool HoldsIds(Type model, int depth)
    {
        var found = false;

        Visit(model, depth, (_, _) => found = true);

        return found;
    }

    // The space of some messages is a property of a model inside them.
    private static bool HoldsTheSpace(Type model, int depth) => PropertiesOf(model).Any(property => property.Name == nameof(ISpaceScoped.SpaceId) || (depth < MaxDepth && ModelOf(property.PropertyType) is { } inner && HoldsTheSpace(inner, depth + 1)));

    private static bool NamesASpace(PropertyInfo property) => property.GetCustomAttribute<LocatesSpaceAttribute>() is { Kind: null };

    private static void Visit(Type type, int depth, Action<PropertyInfo, ResourceKind> onId)
    {
        foreach (var property in PropertiesOf(type))
        {
            if (KindOf(property) is { } kind) onId(property, kind);
            else if (depth < MaxDepth && ModelOf(property.PropertyType) is { } model) Visit(model, depth + 1, onId);
        }
    }

    private static void VisitModels(Type type, int depth, Action<Type> onModel)
    {
        onModel(type);

        if (depth == MaxDepth) return;

        foreach (var model in PropertiesOf(type).Where(property => KindOf(property) == null).Select(property => ModelOf(property.PropertyType)).OfType<Type>()) VisitModels(model, depth + 1, onModel);
    }

    private static IEnumerable<PropertyInfo> PropertiesOf(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.GetIndexParameters().Length == 0);

    // Declared ids a message works out from its other properties, which is what a client fills in.
    private static List<(PropertyInfo Property, ResourceKind Kind)> WorkedOutIdsOf(Type type) => PropertiesOf(type).Where(property => property.SetMethod == null && KindOf(property) != null).Select(property => (property, KindOf(property)!.Value)).ToList();

    private static ResourceKind? KindOf(PropertyInfo property) => property.GetCustomAttribute<ResourceScopeAttribute>()?.Kind ?? property.GetCustomAttribute<LocatesSpaceAttribute>()?.Kind;

    private static Type ModelOf(Type type)
    {
        var model = IsCollection(type) ? ElementOf(type) : type;

        return model is { IsClass: true, IsAbstract: false } && model != typeof(string) && model.Assembly == typeof(ResourceScopeAttribute).Assembly ? model : null;
    }

    private static bool IsCollection(Type type) => type != typeof(string) && ElementOf(type) != null;

    private static Type ElementOf(Type type) => type.IsArray ? type.GetElementType() : type.GetInterfaces().Append(type).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
}
