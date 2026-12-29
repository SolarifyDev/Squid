using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Databases;

/// <param name="Before">The variable the app had the address of its database in until now; null when it had none.</param>
/// <param name="Now">The one it gets it in; null when it gets none any more.</param>
public sealed record DatabaseConnectionChange(string Before, string Now);

/// <summary>What a publish does to the variables an app finds its database with. One that somebody gave a value of their own is never written over: it may be the address of another database.</summary>
public static class DatabaseVariables
{
    /// <summary>The changes that were asked for, and those the database needs.</summary>
    public static List<PlannedAppVariable> AddTo(List<PlannedAppVariable> asked, IReadOnlyList<StoredAppVariable> stored, int environmentId, DatabaseConnectionChange database)
    {
        var wanted = database.Now == null ? [] : DatabaseConnection.For(database.Now);
        var isGivenAlready = database.Before == database.Now;
        var set = wanted.Where(w => IsToBeSet(w.Name, w.Value)).Select(w => new PlannedAppVariable(w.Name, AppVariableChange.Set, false, w.Value)).ToList();
        var left = database.Before == null || isGivenAlready ? [] : DatabaseConnection.For(database.Before).Where(IsLeftOver).Select(old => new PlannedAppVariable(old.Name, AppVariableChange.Remove, false, null)).ToList();

        return [.. asked.Where(a => !set.Any(s => IsFor(a, s.Name))), .. set, .. left];

        bool IsToBeSet(string name, string value)
        {
            var change = asked.Find(a => IsFor(a, name))?.Change;
            var there = stored.Where(v => v.IsNamed(name, null) && v.AppliesIn(environmentId) && !(change == AppVariableChange.Remove && v.IsOwnedIn(environmentId))).ToList();
            var isTaken = change is AppVariableChange.Set or AppVariableChange.Generate || there.Any(v => !(v.IsOwnedIn(environmentId) && !v.IsSensitive && v.StoredValue == value));

            // Once the app has it, what somebody makes of it is theirs, such as another setting in the address.
            if (isTaken && !isGivenAlready) throw Taken(name);

            return !isTaken && there.Count == 0;
        }

        bool IsLeftOver((string Name, string Value) old) => wanted.All(w => !Same(w.Name, old.Name)) && !asked.Any(a => IsFor(a, old.Name)) && stored.Any(v => v.IsNamed(old.Name, null) && v.IsOwnedIn(environmentId) && v.StoredValue == old.Value);
    }

    private static bool IsFor(PlannedAppVariable planned, string name) => planned.Part == null && Same(planned.Name, name);

    private static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private static RecipeInputInvalidException Taken(string name) => new(PlanInputNames.Database, $"the app has a variable '{name}' of its own, which may lead to another database, and Squid does not write over it. Remove it to use the database Squid makes, give the name of another variable (databaseVariable), or leave the database out to go on with that one");
}
