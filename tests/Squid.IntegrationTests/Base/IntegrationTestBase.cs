using System.Collections.Concurrent;
using System.Reflection;
using Autofac.Core;
using Microsoft.EntityFrameworkCore;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Base;

/// <summary>
/// <see cref="TestBase"/> for the integration suite only (the E2E project shares <see cref="TestBase"/> and the test framework and is deliberately
/// left alone). Each class additionally takes part in <see cref="IntegrationClassLifetime{TClass}"/>: at most
/// <see cref="TestConnectionBudget.MaxConcurrentClasses"/> classes run at once, and when a class has run its last test its container is disposed
/// (a container runs the production background loops and owns a Postgres pool, so one nobody disposes keeps a session alive for the whole run).
/// <para>
/// Every test starts from the same empty database. <see cref="TestBase"/> truncates after each test, but the first test of a class used to see what the
/// migrations and the startup seeders wrote (the internal user 8888, built-in roles, ...): a test that inserts such a row itself failed with a duplicate key
/// whenever xUnit happened to run it first. So the database is also cleared once when the class's container is built, before its first test.
/// </para>
/// </summary>
public abstract class IntegrationTestBase<TClass> : TestBase, IClassFixture<IntegrationClassLifetime<TClass>>
{
    protected IntegrationTestBase(string testTopic, string databaseName, Action<ContainerBuilder> extraRegistration = null) : base(testTopic, databaseName, extraRegistration)
    {
        var builtForThisClass = IntegrationContainers.Register(testTopic, typeof(TClass), ((ISharingLifetimeScope)CurrentScope).RootLifetimeScope);

        if (builtForThisClass) ClearDatabaseRecords();
    }
}

public sealed class IntegrationClassLifetime<TClass> : IAsyncLifetime
{
    public async Task InitializeAsync() => await IntegrationContainers.EnterClassAsync().ConfigureAwait(false);

    public Task DisposeAsync()
    {
        IntegrationContainers.LeaveClass(typeof(TClass));

        return Task.CompletedTask;
    }
}

/// <summary>The class gate and the per-topic container bookkeeping. <see cref="TestBase"/> caches containers by topic and never lets go of them; this lets go.</summary>
public static class IntegrationContainers
{
    private static readonly SemaphoreSlim ClassGate = new(TestConnectionBudget.MaxConcurrentClasses);
    private static readonly object Sync = new();
    private static readonly Dictionary<string, HashSet<Type>> ClassesByTopic = new();
    private static readonly Dictionary<string, ILifetimeScope> RootsByTopic = new();

    // TestBase.Containers: the cache that must forget a disposed root so the next class of the topic builds a fresh one. See ContainerCacheIsReachable.
    private static readonly FieldInfo ContainerCache = typeof(TestBase).GetField("Containers", BindingFlags.NonPublic | BindingFlags.Static);

    public static bool ContainerCacheIsReachable => ContainerCache?.GetValue(null) is ConcurrentDictionary<string, IContainer>;

    /// <summary>xUnit's maxParallelThreads does not bound async tests (their continuations leave its context), so without this every class is live at once.</summary>
    public static Task EnterClassAsync() => ClassGate.WaitAsync();

    /// <summary>Records the class under its topic; true when <paramref name="root"/> is a container this topic has not had before (it was just built).</summary>
    public static bool Register(string topic, Type testClass, ILifetimeScope root)
    {
        lock (Sync)
        {
            if (!ClassesByTopic.TryGetValue(topic, out var classes)) ClassesByTopic[topic] = classes = new HashSet<Type>();

            classes.Add(testClass);

            var isNew = !RootsByTopic.TryGetValue(topic, out var known) || !ReferenceEquals(known, root);

            RootsByTopic[topic] = root;

            return isNew;
        }
    }

    public static void LeaveClass(Type testClass)
    {
        try
        {
            foreach (var (root, connectionString) in TakeUnused(testClass)) Dispose(root, connectionString);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[test containers] could not release {testClass.Name}: {ex.Message}");
        }
        finally
        {
            ClassGate.Release();
        }
    }

    private static List<(ILifetimeScope Root, string ConnectionString)> TakeUnused(Type testClass)
    {
        var unused = new List<(ILifetimeScope, string)>();

        lock (Sync)
        {
            foreach (var (topic, classes) in ClassesByTopic.Where(t => t.Value.Contains(testClass)).ToList())
            {
                classes.Remove(testClass);

                if (classes.Count > 0 || !RootsByTopic.Remove(topic, out var root)) continue;

                ClassesByTopic.Remove(topic);
                ((ConcurrentDictionary<string, IContainer>)ContainerCache.GetValue(null)).TryRemove(topic, out _);
                unused.Add((root, ConnectionStringOf(root)));
            }
        }

        return unused;
    }

    private static string ConnectionStringOf(ILifetimeScope root)
    {
        using var scope = root.BeginLifetimeScope();

        return scope.Resolve<SquidDbContext>().Database.GetConnectionString();
    }

    private static void Dispose(ILifetimeScope root, string connectionString)
    {
        root.Dispose();
        TestConnectionStrings.ReleaseIdleSessions(connectionString);
    }
}
