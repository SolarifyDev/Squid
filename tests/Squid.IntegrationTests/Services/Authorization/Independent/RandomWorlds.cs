using System.Text;

namespace Squid.IntegrationTests.Services.Authorization.Independent;

/// <summary>
/// Worlds made from a seed, each in a space of its own so hundreds share one database. The people come in threes: somebody, the same person
/// with one role more, and the same person with their roles stored in the opposite order.
/// </summary>
public static class RandomWorlds
{
    private const int IdsPerWorld = 1000;

    private static readonly string[] Permissions = ["ProjectView", "EnvironmentView", "MachineView", "ChannelView", "VariableView", "ProcessView", "ReleaseView", "DeploymentView", "TaskView"];

    public static IReadOnlyList<World> Make(int seed, int count) => Enumerable.Range(1, count).Select(number => MakeOne(new Random(HashCode(seed, number)), number, count)).ToList();

    // HashCode.Combine differs from run to run; a printed seed has to make the same world again.
    private static int HashCode(int seed, int number) => unchecked(seed * 486187739 + number * 16777619);

    private static World MakeOne(Random random, int space, int count)
    {
        var first = space * IdsPerWorld;
        var groups = Ids(first, 100, random.Next(1, 4));
        var environments = Ids(first, 200, random.Next(1, 5));
        var things = groups.Select(id => new Thing(Kind.ProjectGroup, id, space, Group: id)).Concat(environments.Select(id => new Thing(Kind.Environment, id, space, null, null, id))).ToList();

        for (var n = 0; n < random.Next(1, 6); n++) AddProject(things, random, space, first + 300 + n, groups, environments);

        things.AddRange(Ids(first, 400, random.Next(0, 5)).Select(id => new Thing(Kind.Machine, id, space, null, null, Some(random, environments, atLeast: 1))));
        things.Add(new Thing(Kind.VariableSet, first + 590, space));

        return new World(space, things, People(random, space, first, count, things));
    }

    private static void AddProject(List<Thing> things, Random random, int space, int id, int[] groups, int[] environments)
    {
        var group = groups[random.Next(groups.Length)];

        things.Add(new Thing(Kind.Project, id, space, id, group));
        things.Add(new Thing(Kind.Channel, id + 200, space, id, group));
        things.Add(new Thing(Kind.VariableSet, id + 210, space, id, group));
        things.Add(new Thing(Kind.Process, id + 220, space, id, group));
        things.Add(new Thing(Kind.Release, id + 230, space, id, group));

        foreach (var (environment, n) in Some(random, environments, atLeast: 0).Select((environment, n) => (environment, n)))
        {
            things.Add(new Thing(Kind.Deployment, id + 300 + n * 10, space, id, group, environment));
            things.Add(new Thing(Kind.Task, id + 350 + n * 10, space, id, group, environment));
        }
    }

    // ── People ──────────────────────────────────────────────────────────────────────────────────

    private static List<Person> People(Random random, int space, int first, int count, List<Thing> things)
    {
        var grants = Enumerable.Range(0, random.Next(0, 4)).Select(n => MakeGrant(random, first + 10 + n, space, count, things)).ToList();
        var one = MakeGrant(random, first + 19, space, count, things);

        return [new Person(first + 1, "somebody", grants), new Person(first + 2, "with one role more", [.. grants.Select(g => g with { Id = g.Id + 10 }), one with { Id = first + 29 }]), new Person(first + 3, "the other way round", grants.AsEnumerable().Reverse().Select((g, n) => g with { Id = first + 30 + n }).ToList())];
    }

    private static Grant MakeGrant(Random random, int id, int space, int count, List<Thing> things)
    {
        var permissions = Permissions.Where(_ => random.Next(100) < 70).ToList();
        if (random.Next(100) < 3) permissions.Add("AdministerSystem");

        int? where = random.Next(100) switch { < 80 => space, < 90 => null, _ => random.Next(1, count + 1) };

        return new Grant(id, permissions, where, Limit(random, things, Kind.Project), Limit(random, things, Kind.ProjectGroup), Limit(random, things, Kind.Environment));
    }

    private static int[] Limit(Random random, List<Thing> things, Kind kind)
    {
        if (random.Next(100) < 55) return [];

        return Some(random, things.Where(thing => thing.Kind == kind).Select(thing => thing.Id).ToArray(), atLeast: 1);
    }

    private static int[] Ids(int first, int offset, int count) => Enumerable.Range(first + offset, count).ToArray();

    private static int[] Some(Random random, int[] from, int atLeast)
    {
        var chosen = from.Where(_ => random.Next(2) == 0).ToArray();

        return chosen.Length >= atLeast ? chosen : [from[random.Next(from.Length)]];
    }

    // ── Rows ────────────────────────────────────────────────────────────────────────────────────

    public static string Sql(IReadOnlyList<World> worlds)
    {
        var sql = new StringBuilder();

        foreach (var world in worlds)
        {
            sql.AppendLine($"INSERT INTO space (id, name, slug, is_default, json, task_queue_stopped, last_modified_date) VALUES ({world.Space}, 'S{world.Space}', 's{world.Space}', false, '{{}}', false, now());");

            foreach (var thing in world.Things) sql.AppendLine(SqlOf(thing));
            foreach (var person in world.People) AppendPerson(sql, person, world.Space);
        }

        return sql.ToString();
    }

    private static string SqlOf(Thing t) => t.Kind switch
    {
        Kind.ProjectGroup => $"INSERT INTO project_group (id, name, slug, space_id) VALUES ({t.Id}, 'G{t.Id}', 'g{t.Id}', {t.Space});",
        Kind.Environment => $"INSERT INTO environment (id, name, slug, space_id, sort_order, last_modified_date) VALUES ({t.Id}, 'E{t.Id}', 'e{t.Id}', {t.Space}, 0, now());",
        Kind.Project => $"INSERT INTO project (id, name, slug, is_disabled, variable_set_id, deployment_process_id, project_group_id, lifecycle_id, auto_create_release, json, included_library_variable_set_ids, discrete_channel_release, space_id, last_modified_date) VALUES ({t.Id}, 'P{t.Id}', 'p{t.Id}', false, {t.Id + 210}, {t.Id + 220}, {t.Group}, 0, false, '{{}}', '', false, {t.Space}, now());",
        Kind.Channel => $"INSERT INTO channel (id, name, slug, project_id, lifecycle_id, space_id, is_default) VALUES ({t.Id}, 'C{t.Id}', 'c{t.Id}', {t.Project}, 0, {t.Space}, true);",
        Kind.VariableSet => $"INSERT INTO variable_set (id, owner_type, owner_id, space_id, name, version, last_modified_date) VALUES ({t.Id}, {(t.Project == null ? 2 : 1)}, {t.Project ?? t.Id}, {t.Space}, 'V{t.Id}', 1, now());{(t.Project == null ? $" INSERT INTO library_variable_set (id, name, variable_set_id, content_type, json, space_id, version) VALUES ({t.Id}, 'L{t.Id}', {t.Id}, 'Variables', '{{}}', {t.Space}, 1);" : "")}",
        Kind.Process => $"INSERT INTO deployment_process (id, version, space_id, project_id, last_modified_date) VALUES ({t.Id}, 1, {t.Space}, {t.Project}, now());",
        Kind.Release => $"INSERT INTO release (id, version, created_date, project_id, project_variable_set_snapshot_id, project_deployment_process_snapshot_id, channel_id, space_id, last_modified_date) VALUES ({t.Id}, '1.0.0', now(), {t.Project}, 0, 0, {t.Project + 200}, {t.Space}, now());",
        Kind.Deployment => $"INSERT INTO deployment (id, name, task_id, space_id, channel_id, project_id, release_id, environment_id, machine_id, json, deployed_by, deployed_to_machine_ids, created_date) VALUES ({t.Id}, 'D{t.Id}', {t.Id + 50}, {t.Space}, {t.Project + 200}, {t.Project}, {t.Project + 230}, {t.Environments[0]}, 0, '{{}}', 0, '', now()); INSERT INTO event (id, category, space_id, project_id, environment_id, occurred) VALUES ({t.Id}, 1, {t.Space}, {t.Project}, {t.Environments[0]}, now());",
        Kind.Task => $"INSERT INTO server_task (id, name, description, queue_time, state, has_warnings_or_errors, project_id, environment_id, duration_seconds, space_id, last_modified_date, server_task_type, server_node_id, batch_id, state_order, weight, json, data_version) VALUES ({t.Id}, 'Deploy', '', now(), 'Success', false, {t.Project}, {t.Environments[0]}, 0, {t.Space}, now(), 'Deploy', '00000000-0000-0000-0000-000000000001', 0, 0, 0, '{{}}', '\\x00');",
        Kind.Machine => $"INSERT INTO machine (id, name, is_disabled, roles, environment_ids, slug, space_id, endpoint) VALUES ({t.Id}, 'M{t.Id}', false, '[]', '[{string.Join(",", t.Environments)}]', 'm{t.Id}', {t.Space}, '{{\"CommunicationStyle\":\"None\"}}');",
        _ => throw new ArgumentOutOfRangeException(nameof(t), t.Kind, "Write the row of the new kind of thing")
    };

    // Each grant has a role and a team of its own.
    private static void AppendPerson(StringBuilder sql, Person person, int space)
    {
        sql.AppendLine($"INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, created_date, last_modified_date) VALUES ({person.Id}, 'u{person.Id}', 'U{person.Id}', '', '', now(), now());");

        foreach (var grant in person.Grants)
        {
            sql.AppendLine($"INSERT INTO user_role (id, name) VALUES ({grant.Id}, 'R{grant.Id}'); INSERT INTO team (id, name, space_id) VALUES ({grant.Id}, 'T{grant.Id}', {space}); INSERT INTO team_member (team_id, user_id) VALUES ({grant.Id}, {person.Id});");
            sql.AppendLine($"INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) VALUES ({grant.Id}, {grant.Id}, {grant.Id}, {grant.Space?.ToString() ?? "NULL"});");

            foreach (var permission in grant.Permissions) sql.AppendLine($"INSERT INTO user_role_permission (user_role_id, permission) VALUES ({grant.Id}, '{permission}');");
            foreach (var id in grant.Projects) sql.AppendLine($"INSERT INTO scoped_user_role_project (scoped_user_role_id, project_id) VALUES ({grant.Id}, {id});");
            foreach (var id in grant.Groups) sql.AppendLine($"INSERT INTO scoped_user_role_project_group (scoped_user_role_id, project_group_id) VALUES ({grant.Id}, {id});");
            foreach (var id in grant.Environments) sql.AppendLine($"INSERT INTO scoped_user_role_environment (scoped_user_role_id, environment_id) VALUES ({grant.Id}, {id});");
        }
    }
}
