using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes;

/// <summary>
/// What an app is given to find its database with, in the form that goes with the name of the variable it reads. The password is never written into them: they name the project's variable that has it, so
/// there is one place to change it, and nothing here is a secret.
/// </summary>
public static class DatabaseConnection
{
    public const string UsualVariable = "DATABASE_URL";

    private const string DotNetSection = "ConnectionStrings__";
    private const string LibraryHost = "PGHOST";
    private const string SpringUrl = "SPRING_DATASOURCE_URL";
    private const string Password = "#{" + AppDatabase.PasswordVariable + "}";
    private const string Address = AppDatabase.HostName + ":5432/" + AppDatabase.Account;

    /// <summary>The names of the variables that take the whole connection, the most usual first; an app that reads one is given that one.</summary>
    private static readonly string[] KnownNames = [UsualVariable, "POSTGRES_URL", "POSTGRESQL_URL", "POSTGRES_URI", "DATABASE_URI", "DB_URL", "PG_URL", SpringUrl, LibraryHost];

    public static IReadOnlyList<(string Name, string Value)> For(string variable) => variable switch
    {
        LibraryHost => [(LibraryHost, AppDatabase.HostName), ("PGPORT", "5432"), ("PGUSER", AppDatabase.Account), ("PGDATABASE", AppDatabase.Account), ("PGPASSWORD", Password)],
        SpringUrl => [(SpringUrl, $"jdbc:postgresql://{Address}"), ("SPRING_DATASOURCE_USERNAME", AppDatabase.Account), ("SPRING_DATASOURCE_PASSWORD", Password)],
        _ when variable.StartsWith(DotNetSection, StringComparison.OrdinalIgnoreCase) => [(variable, $"Host={AppDatabase.HostName};Port=5432;Database={AppDatabase.Account};Username={AppDatabase.Account};Password={Password}")],
        _ => [(variable, $"postgresql://{AppDatabase.Account}:{Password}@{Address}")]
    };

    /// <summary>The variable the project says it reads its database from; null when it names none that is known.</summary>
    public static string FindVariable(PackageFacts facts)
    {
        var names = (facts.Variables ?? []).Select(v => v.Name).Where(n => n != null).ToList();

        return KnownNames.FirstOrDefault(names.Contains) ?? names.FirstOrDefault(n => n.StartsWith(DotNetSection, StringComparison.OrdinalIgnoreCase) && n.Length > DotNetSection.Length);
    }
}
