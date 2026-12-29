using System.Text;
using Squid.Message.Enums;

namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary>
/// One installation, written as plain rows so the same world can be put into a database of an earlier version before it is upgraded. Ids of
/// different kinds never overlap, so an id read as the wrong kind finds nothing. Space Main has projects Shop and Site in group Front and
/// Billing in group Back, environments Test and Production; space Other has one of everything. Each space also has what a deleted project
/// leaves behind.
/// </summary>
public static class FrozenWorld
{
    public const int Main = 1, Other = 2;
    public const int Front = 11, Back = 12, OtherGroup = 13;
    public const int Shop = 101, Billing = 102, Site = 103, OtherProject = 104, Gone = 107, OtherGone = 108;
    public const int Test = 201, Production = 202, OtherEnvironment = 203;
    public const int FirstCaller = 3000;
    public const int FirstIdMadeLater = 1000001;
    public const int Colleague = 2999, SystemTeam = 1803;
    private const int EveryoneTeam = 1805;

    public static string AccessSql(int projectId, ProjectAccess access) => $"INSERT INTO project_access (project_id, space_id, access) VALUES ({projectId}, {Main}, {(int)access});";

    /// <summary>A project (or the other space's) together with everything that hangs off it in one environment.</summary>
    public sealed record Place(string Name, int Project, int Group, int Environment, int Machine, int Deployment, int Task, int Interruption, int SpaceShelf)
    {
        private int Nth => Project - Shop;

        public int IdOf(ResourceKind kind) => kind switch
        {
            ResourceKind.Project => Project,
            ResourceKind.ProjectGroup => Group,
            ResourceKind.Environment => Environment,
            ResourceKind.Release => 701 + Nth,
            ResourceKind.Deployment => Deployment,
            ResourceKind.DeploymentProcess => 501 + Nth,
            ResourceKind.DeploymentStep => 511 + Nth,
            ResourceKind.DeploymentAction => 521 + Nth,
            ResourceKind.Runbook => 2401 + Nth,
            ResourceKind.RunbookRun => 2461 + (Task - 901),
            ResourceKind.Channel => 601 + Nth,
            ResourceKind.ServerTask => Task,
            ResourceKind.VariableSet => 401 + Nth,
            ResourceKind.Machine => Machine,
            ResourceKind.Interruption => Interruption,
            ResourceKind.Lifecycle => 1201 + SpaceShelf,
            ResourceKind.DeploymentAccount => 1301 + SpaceShelf,
            ResourceKind.Certificate => 1401 + SpaceShelf,
            ResourceKind.ExternalFeed => 1501 + SpaceShelf,
            ResourceKind.MachinePolicy => 1601 + SpaceShelf,
            ResourceKind.TargetTag => 1701 + SpaceShelf,
            ResourceKind.Team => 1801 + SpaceShelf,
            ResourceKind.ScopedUserRole => 2001 + SpaceShelf,
            ResourceKind.LibraryVariableSet => 1901 + SpaceShelf,
            ResourceKind.AppSetup => 2501 + Nth,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Give the new kind of resource an id in the frozen world")
        };

        public int RunbookResourceId(ResourceKind kind) => kind switch
        {
            ResourceKind.DeploymentProcess => 2411 + Nth,
            ResourceKind.DeploymentStep => 2421 + Nth,
            _ => IdOf(kind)
        };
    }

    public static readonly Place ShopInTest = new("Shop in Test", Shop, Front, Test, 301, 801, 901, 1001, 0);
    public static readonly Place ShopInProduction = new("Shop in Production", Shop, Front, Production, 302, 802, 902, 1002, 0);
    public static readonly Place BillingInProduction = new("Billing in Production", Billing, Back, Production, 302, 804, 904, 1004, 0);
    public static readonly Place OtherSpace = new("the other space", OtherProject, OtherGroup, OtherEnvironment, 304, 806, 906, 1006, 1);

    /// <summary>The project's own row is gone; everything it had is still there.</summary>
    public static readonly Place DeletedProject = new("a deleted project", Gone, Front, Test, 301, 807, 909, 1009, 0);
    public static readonly Place DeletedInOtherSpace = new("a deleted project of the other space", OtherGone, OtherGroup, OtherEnvironment, 304, 808, 910, 1010, 1);

    public static int UserIdOf(FrozenCaller caller) => FirstCaller + FrozenCallers.All.ToList().FindIndex(other => other.Name == caller.Name);

    /// <summary>What the last released version has no tables for yet: put in after its database was upgraded.</summary>
    public static string SqlSinceTheLastRelease() => $$"""
        -- One finished run per project that published it, the retired ones included.
        INSERT INTO app_setup_run (id, space_id, user_id, project_id, package_id, version, seen_project_id, seen_deployment_id, status, step, created_date, finished_date)
          SELECT 2400 + p.id, p.space_id, 2999, p.id, 'package-' || p.id, '1.0.0', 0, 0, 'Succeeded', 'Verify', {{Day}}, {{Day}} FROM (SELECT id, space_id FROM project UNION SELECT 107, 1 UNION SELECT 108, 2) p;
        """;

    /// <summary>The rows, for a database whose built-in roles already exist by name.</summary>
    public static string Sql()
    {
        var sql = new StringBuilder(Things);

        sql.AppendLine($"INSERT INTO user_role (name, is_built_in) VALUES ('{FrozenCallers.CustomRole}', false);");
        foreach (var permission in FrozenCallers.CustomPermissions) sql.AppendLine($"INSERT INTO user_role_permission (user_role_id, permission) SELECT id, '{permission}' FROM user_role WHERE name = '{FrozenCallers.CustomRole}';");

        foreach (var caller in FrozenCallers.All.Where(caller => !caller.IsInternal && !caller.IsUnidentified)) AppendCaller(sql, caller);

        sql.AppendLine(AfterCallers);

        return sql.ToString();
    }

    /// <summary>The built-in roles as an earlier version left them: there by name, brought up to date by the next start.</summary>
    public static string BuiltInRoleNamesSql() => string.Concat(FrozenCallers.Roles.Where(role => role != FrozenCallers.CustomRole).Select(role => $"INSERT INTO user_role (name, is_built_in) VALUES ('{role}', true);\n"));

    private static void AppendCaller(StringBuilder sql, FrozenCaller caller)
    {
        var userId = UserIdOf(caller);

        sql.AppendLine($"INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, is_service, created_date, last_modified_date) VALUES ({userId}, 'caller{userId}', 'CALLER{userId}', 'Caller {userId}', 'none', false, false, {Sql(caller.IsService)}, {Day}, {Day});");

        if (caller.HasTeamWithoutRole) AppendTeam(sql, userId * 10, userId, Main);

        for (var i = 0; i < caller.Grants.Length; i++) AppendGrant(sql, caller, caller.Grants[i], userId * 10 + i, userId);
    }

    private static void AppendGrant(StringBuilder sql, FrozenCaller caller, FrozenGrant grant, int id, int userId)
    {
        var teamId = caller.ThroughEveryone ? EveryoneTeam : id;

        if (caller.ThroughEveryone) sql.AppendLine($"INSERT INTO team_member (team_id, user_id) VALUES ({teamId}, {userId});");
        else AppendTeam(sql, teamId, userId, caller.OwnersTeamOf == null ? grant.Space ?? 0 : 0);

        if (caller.OwnersTeamOf is { } space) sql.AppendLine($"UPDATE space SET owner_team_id = {teamId} WHERE id = {space};");

        sql.AppendLine($"INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT {id}, {teamId}, id, {grant.Space?.ToString() ?? "NULL"} FROM user_role WHERE name = '{grant.Role}';");

        AppendScope(sql, "project", id, grant.Projects);
        AppendScope(sql, "project_group", id, grant.Groups);
        AppendScope(sql, "environment", id, grant.Environments);
    }

    private static void AppendTeam(StringBuilder sql, int teamId, int userId, int spaceId)
    {
        sql.AppendLine($"INSERT INTO team (id, name, space_id) VALUES ({teamId}, 'Team {teamId}', {spaceId});");
        sql.AppendLine($"INSERT INTO team_member (team_id, user_id) VALUES ({teamId}, {userId});");
    }

    private static void AppendScope(StringBuilder sql, string dimension, int grantId, int[] ids)
    {
        foreach (var id in ids ?? []) sql.AppendLine($"INSERT INTO scoped_user_role_{dimension} (scoped_user_role_id, {dimension}_id) VALUES ({grantId}, {id});");
    }

    private static string Sql(bool value) => value ? "true" : "false";

    private const string Day = "'2026-01-02 03:04:05+00'";

    private const string Things = $$"""
        INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, is_service, created_date, last_modified_date) VALUES
          (2999, 'colleague', 'COLLEAGUE', 'Colleague', 'none', false, false, true, {{Day}}, {{Day}});
        INSERT INTO user_account_api_key (id, user_account_id, api_key, description, is_disabled, created_date, key_hash, key_hint) VALUES (2101, 2999, 'none', 'Colleague key', false, {{Day}}, 'none', 'none');
        INSERT INTO space (id, name, slug, is_default, json, task_queue_stopped, last_modified_date) VALUES (1, 'Main', 'main', true, '{}', false, {{Day}}), (2, 'Other', 'other', false, '{}', false, {{Day}});
        INSERT INTO project_group (id, name, slug, space_id) VALUES (11, 'Front', 'front', 1), (12, 'Back', 'back', 1), (13, 'Other group', 'other-group', 2);
        INSERT INTO lifecycle (id, name, slug, space_id) VALUES (1201, 'Lifecycle', 'lifecycle', 1), (1202, 'Other lifecycle', 'other-lifecycle', 2);
        INSERT INTO environment (id, name, slug, space_id, sort_order, last_modified_date, is_protected) VALUES (201, 'Test', 'test', 1, 1, {{Day}}, false), (202, 'Production', 'production', 1, 2, {{Day}}, true), (203, 'Other environment', 'other-environment', 2, 1, {{Day}}, false);
        INSERT INTO phase (id, lifecycle_id, name, minimum_environments_before_promotion, is_optional_phase, is_priority_phase, sort_order) VALUES (1211, 1201, 'Test', 0, false, false, 1), (1212, 1201, 'Production', 0, false, false, 2), (1213, 1202, 'Only', 0, false, false, 1);
        INSERT INTO phase_environment (phase_id, environment_id, target_type) VALUES (1211, 201, 0), (1212, 202, 0), (1213, 203, 0);
        INSERT INTO project (id, name, slug, is_disabled, variable_set_id, deployment_process_id, project_group_id, lifecycle_id, auto_create_release, json, included_library_variable_set_ids, discrete_channel_release, space_id, last_modified_date) VALUES
          (101, 'Shop', 'shop', false, 401, 501, 11, 1201, false, '{}', '', false, 1, {{Day}}),
          (102, 'Billing', 'billing', false, 402, 502, 12, 1201, false, '{}', '', false, 1, {{Day}}),
          (103, 'Site', 'site', false, 403, 503, 11, 1201, false, '{}', '', false, 1, {{Day}}),
          (104, 'Elsewhere', 'elsewhere', false, 404, 504, 13, 1202, false, '{}', '', false, 2, {{Day}});
        INSERT INTO variable_set (id, owner_type, owner_id, space_id, name, version, last_modified_date) VALUES
          (401, 1, 101, 1, 'Shop', 1, {{Day}}), (402, 1, 102, 1, 'Billing', 1, {{Day}}), (403, 1, 103, 1, 'Site', 1, {{Day}}), (404, 1, 104, 2, 'Elsewhere', 1, {{Day}}),
          (405, 2, 1901, 1, 'Shared', 1, {{Day}}), (406, 2, 1902, 2, 'Other shared', 1, {{Day}});
        INSERT INTO library_variable_set (id, name, variable_set_id, content_type, json, space_id, version) VALUES (1901, 'Shared', 405, 'Variables', '{}', 1, 1), (1902, 'Other shared', 406, 'Variables', '{}', 2, 1);
        INSERT INTO variable (id, variable_set_id, name, value, type, is_sensitive, sort_order) SELECT 420 + n, 400 + n, 'Name' || n, 'value' || n, 1, false, 0 FROM generate_series(1, 6) n;
        INSERT INTO deployment_process (id, version, space_id, project_id, last_modified_date) VALUES (501, 1, 1, 101, {{Day}}), (502, 1, 1, 102, {{Day}}), (503, 1, 1, 103, {{Day}}), (504, 1, 2, 104, {{Day}});
        INSERT INTO deployment_step (id, process_id, step_order, name, step_type) SELECT 510 + n, 500 + n, 1, 'Step ' || n, 'Action' FROM generate_series(1, 4) n;
        INSERT INTO deployment_action (id, step_id, action_order, name, action_type) SELECT 520 + n, 510 + n, 1, 'Action ' || n, 'Squid.Script' FROM generate_series(1, 4) n;
        INSERT INTO channel (id, name, slug, project_id, lifecycle_id, space_id, is_default) VALUES (601, 'Shop channel', 'shop-channel', 101, 1201, 1, true), (602, 'Billing channel', 'billing-channel', 102, 1201, 1, true), (603, 'Site channel', 'site-channel', 103, 1201, 1, true), (604, 'Elsewhere channel', 'elsewhere-channel', 104, 1202, 2, true);
        INSERT INTO release (id, version, created_date, project_id, project_variable_set_snapshot_id, project_deployment_process_snapshot_id, channel_id, space_id, last_modified_date) VALUES
          (701, '1.0.0', {{Day}}, 101, 0, 0, 601, 1, {{Day}}), (702, '1.0.0', {{Day}}, 102, 0, 0, 602, 1, {{Day}}), (703, '1.0.0', {{Day}}, 103, 0, 0, 603, 1, {{Day}}), (704, '1.0.0', {{Day}}, 104, 0, 0, 604, 2, {{Day}}), (711, '1.1.0', {{Day}}, 101, 0, 0, 601, 1, {{Day}});
        INSERT INTO server_task (id, name, description, queue_time, start_time, completed_time, state, has_warnings_or_errors, project_id, environment_id, duration_seconds, space_id, last_modified_date, server_task_type) VALUES
          (901, 'Deploy', 'Shop to Test', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 101, 201, 1, 1, {{Day}}, 'Deploy'),
          (902, 'Deploy', 'Shop to Production', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 101, 202, 1, 1, {{Day}}, 'Deploy'),
          (903, 'Deploy', 'Billing to Test', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 102, 201, 1, 1, {{Day}}, 'Deploy'),
          (904, 'Deploy', 'Billing to Production', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 102, 202, 1, 1, {{Day}}, 'Deploy'),
          (905, 'Deploy', 'Site to Test', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 103, 201, 1, 1, {{Day}}, 'Deploy'),
          (906, 'Deploy', 'Elsewhere', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 104, 203, 1, 2, {{Day}}, 'Deploy'),
          (907, 'Health', 'Health check of the space', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 0, 0, 1, 1, {{Day}}, 'Health'),
          (908, 'Retention', 'Of no space', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 0, 0, 1, 0, {{Day}}, 'Retention');
        UPDATE server_task SET server_node_id = '00000000-0000-0000-0000-000000000001', batch_id = 0, state_order = 0, weight = 0, json = '{}', data_version = '\x00', job_id = '' WHERE id BETWEEN 901 AND 908;
        -- One Runbook per live project, with its own process and variables, and a completed run in each environment where it deployed.
        INSERT INTO deployment_process (id, version, space_id, project_id, last_modified_date, process_kind, owner_id)
          SELECT 2310 + id, 1, space_id, id, {{Day}}, 1, 2300 + id FROM project;
        INSERT INTO deployment_step (id, process_id, step_order, name, step_type)
          SELECT 2320 + id, 2310 + id, 1, name || ' maintenance', 'Action' FROM project;
        INSERT INTO variable_set (id, owner_type, owner_id, space_id, name, version, last_modified_date)
          SELECT 2330 + id, 4, 2300 + id, space_id, name || ' maintenance', 1, {{Day}} FROM project;
        INSERT INTO runbook (id, project_id, space_id, name, process_id, variable_set_id)
          SELECT 2300 + id, id, space_id, name || ' maintenance', 2310 + id, 2330 + id FROM project;
        -- Gzip of {"Steps":[]}
        INSERT INTO runbook_snapshot (id, runbook_id, version, published_at, published_by, snapshot_data, content_hash, uncompressed_size)
          SELECT id + 40, id, 1, {{Day}}, 2999, decode('H4sIAAAAAAAC/6tWCi5JLShWsoqOrQUA4vCbkwwAAAA=', 'base64'), 'frozen', 12 FROM runbook;
        UPDATE runbook SET published_snapshot_id = id + 40;
        INSERT INTO server_task (id, name, description, queue_time, start_time, completed_time, state, has_warnings_or_errors, project_id, environment_id, duration_seconds, space_id, last_modified_date, server_task_type, server_node_id, batch_id, state_order, weight, json, data_version, job_id)
          SELECT id + 1550, 'Runbook', description, queue_time, start_time, completed_time, state, false, project_id, environment_id, 1, space_id, last_modified_date, 'Runbook', server_node_id, 0, 0, 0, json, data_version, '' FROM server_task WHERE id BETWEEN 901 AND 906;
        INSERT INTO runbook_run (id, runbook_id, snapshot_id, server_task_id, project_id, space_id, environment_id, initiated_by, created_date)
          SELECT id + 10, project_id + 2300, project_id + 2340, id, project_id, space_id, environment_id, 2999, {{Day}} FROM server_task WHERE id BETWEEN 2451 AND 2456;
        INSERT INTO deployment (id, name, task_id, space_id, channel_id, project_id, release_id, environment_id, machine_id, json, deployed_by, deployed_to_machine_ids, created_date) VALUES
          (801, 'Shop to Test', 901, 1, 601, 101, 701, 201, 0, '{}', 2999, '301', {{Day}}), (802, 'Shop to Production', 902, 1, 601, 101, 701, 202, 0, '{}', 2999, '302', {{Day}}),
          (803, 'Billing to Test', 903, 1, 602, 102, 702, 201, 0, '{}', 2999, '301', {{Day}}), (804, 'Billing to Production', 904, 1, 602, 102, 702, 202, 0, '{}', 2999, '302', {{Day}}),
          (805, 'Site to Test', 905, 1, 603, 103, 703, 201, 0, '{}', 2999, '301', {{Day}}), (806, 'Elsewhere', 906, 2, 604, 104, 704, 203, 0, '{}', 2999, '304', {{Day}});
        INSERT INTO deployment_completion (id, deployment_id, state, completed_time, space_id) SELECT 1050 + n, 800 + n, 'Success', {{Day}}, CASE WHEN n = 6 THEN 2 ELSE 1 END FROM generate_series(1, 6) n;
        INSERT INTO deployment_interruption (id, server_task_id, deployment_id, step_name, action_name, space_id, interruption_type) SELECT 1000 + n, 900 + n, 800 + n, 'Approve', 'Approve', CASE WHEN n = 6 THEN 2 ELSE 1 END, 0 FROM generate_series(1, 6) n;
        INSERT INTO event (id, category, space_id, project_id, environment_id, deployment_id, release_id, server_task_id, machine_id, occurred) SELECT 1100 + d.id - 800, 1, d.space_id, d.project_id, d.environment_id, d.id, d.release_id, d.task_id, d.deployed_to_machine_ids::int, {{Day}} FROM deployment d;
        INSERT INTO event (id, category, space_id, occurred) VALUES (1107, 1, 1, {{Day}});
        INSERT INTO variable_set (id, owner_type, owner_id, space_id, name, version, last_modified_date) VALUES (407, 1, 107, 1, 'Retired', 1, {{Day}}), (408, 1, 108, 2, 'Retired elsewhere', 1, {{Day}});
        INSERT INTO variable (id, variable_set_id, name, value, type, is_sensitive, sort_order) VALUES (427, 407, 'Name7', 'value7', 1, false, 0), (428, 408, 'Name8', 'value8', 1, false, 0);
        INSERT INTO deployment_process (id, version, space_id, project_id, last_modified_date) VALUES (507, 1, 1, 107, {{Day}}), (508, 1, 2, 108, {{Day}});
        INSERT INTO deployment_step (id, process_id, step_order, name, step_type) VALUES (517, 507, 1, 'Step 7', 'Action'), (518, 508, 1, 'Step 8', 'Action');
        INSERT INTO deployment_action (id, step_id, action_order, name, action_type) VALUES (527, 517, 1, 'Action 7', 'Squid.Script'), (528, 518, 1, 'Action 8', 'Squid.Script');
        INSERT INTO channel (id, name, slug, project_id, lifecycle_id, space_id, is_default) VALUES (607, 'Retired channel', 'retired-channel', 107, 1201, 1, true), (608, 'Retired channel elsewhere', 'retired-channel-elsewhere', 108, 1202, 2, true);
        INSERT INTO release (id, version, created_date, project_id, project_variable_set_snapshot_id, project_deployment_process_snapshot_id, channel_id, space_id, last_modified_date) VALUES
          (707, '1.0.0', {{Day}}, 107, 0, 0, 607, 1, {{Day}}), (708, '1.0.0', {{Day}}, 108, 0, 0, 608, 2, {{Day}});
        INSERT INTO server_task (id, name, description, queue_time, start_time, completed_time, state, has_warnings_or_errors, project_id, environment_id, duration_seconds, space_id, last_modified_date, server_task_type, server_node_id, batch_id, state_order, weight, json, data_version, job_id) VALUES
          (909, 'Deploy', 'Retired to Test', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 107, 201, 1, 1, {{Day}}, 'Deploy', '00000000-0000-0000-0000-000000000001', 0, 0, 0, '{}', '\x00', ''),
          (910, 'Deploy', 'Retired elsewhere', {{Day}}, {{Day}}, {{Day}}, 'Success', false, 108, 203, 1, 2, {{Day}}, 'Deploy', '00000000-0000-0000-0000-000000000001', 0, 0, 0, '{}', '\x00', '');
        INSERT INTO deployment (id, name, task_id, space_id, channel_id, project_id, release_id, environment_id, machine_id, json, deployed_by, deployed_to_machine_ids, created_date) VALUES
          (807, 'Retired to Test', 909, 1, 607, 107, 707, 201, 0, '{}', 2999, '301', {{Day}}), (808, 'Retired elsewhere', 910, 2, 608, 108, 708, 203, 0, '{}', 2999, '304', {{Day}});
        INSERT INTO deployment_completion (id, deployment_id, state, completed_time, space_id) VALUES (1057, 807, 'Success', {{Day}}, 1), (1058, 808, 'Success', {{Day}}, 2);
        INSERT INTO deployment_interruption (id, server_task_id, deployment_id, step_name, action_name, space_id, interruption_type) VALUES (1009, 909, 807, 'Approve', 'Approve', 1, 0), (1010, 910, 808, 'Approve', 'Approve', 2, 0);
        INSERT INTO event (id, category, space_id, project_id, environment_id, deployment_id, release_id, server_task_id, occurred) VALUES (1109, 1, 1, 107, 201, 807, 707, 909, {{Day}}), (1110, 1, 2, 108, 203, 808, 708, 910, {{Day}});
        INSERT INTO deployment_account (id, space_id, name, slug, account_type) VALUES (1301, 1, 'Account', 'account', 1), (1302, 2, 'Other account', 'other-account', 1);
        INSERT INTO certificate (id, space_id, name, certificate_data, thumbprint, not_after, not_before, last_modified_date) VALUES (1401, 1, 'Certificate', 'none', 'aa', {{Day}}, {{Day}}, {{Day}}), (1402, 2, 'Other certificate', 'none', 'bb', {{Day}}, {{Day}}, {{Day}});
        INSERT INTO external_feed (id, feed_type, feed_uri, name, slug, space_id, last_modified_date) VALUES (1501, 'BuiltIn', '', 'Packages', 'packages', 1, {{Day}}), (1502, 'BuiltIn', '', 'Other packages', 'other-packages', 2, {{Day}});
        DELETE FROM package_store;
        INSERT INTO package_store (id, name, kind, is_default) VALUES (2301, 'Store', 'Database', true);
        INSERT INTO builtin_package (id, space_id, feed_id, package_id, version, file_extension, size_bytes, sha256, store_id, blob_key, published_date, source) VALUES
          (2201, 1, 1501, 'shop-web', '1.0.0', '.zip', 1, 'aa', 2301, 'a', {{Day}}, 'upload'), (2202, 1, 1501, 'billing-web', '1.0.0', '.zip', 1, 'bb', 2301, 'b', {{Day}}, 'upload'), (2203, 2, 1502, 'elsewhere-web', '1.0.0', '.zip', 1, 'cc', 2301, 'c', {{Day}}, 'upload');
        INSERT INTO machine_policy (id, space_id, name, is_default) VALUES (1601, 1, 'Policy', true), (1602, 2, 'Other policy', true);
        INSERT INTO machine (id, name, is_disabled, roles, environment_ids, slug, machine_policy_id, space_id, endpoint) VALUES
          (301, 'Server in Test', false, '["web"]', '[201]', 'server-test', 1601, 1, '{"CommunicationStyle":"None"}'), (302, 'Server in Production', false, '["web"]', '[202]', 'server-production', 1601, 1, '{"CommunicationStyle":"None"}'),
          (303, 'Server in Two', false, '["web"]', '[201,202]', 'server-both', 1601, 1, '{"CommunicationStyle":"None"}'), (304, 'Other server', false, '["web"]', '[203]', 'other-server', 1602, 2, '{"CommunicationStyle":"None"}');
        INSERT INTO target_tag (id, name, space_id) VALUES (1701, 'web', 1), (1702, 'other-web', 2);
        INSERT INTO team (id, name, space_id, is_built_in) VALUES (1801, 'Ordinary team', 1, false), (1802, 'Other team', 2, false), (1803, 'System team', 0, false), (1805, 'Everyone', 0, true);
        INSERT INTO team_member (team_id, user_id) VALUES (1801, 2999), (1802, 2999), (1803, 2999);
        INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 2001, 1801, id, 1 FROM user_role WHERE name = 'Project Viewer';
        INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 2002, 1802, id, 2 FROM user_role WHERE name = 'Project Viewer';
        INSERT INTO scoped_user_role (id, team_id, user_role_id, space_id) SELECT 2003, 1803, id, NULL FROM user_role WHERE name = 'Project Viewer';

        """;

    // New rows made while a message runs must not meet the ids above.
    private const string AfterCallers = """
        DO $$
        DECLARE s record;
        BEGIN
          FOR s IN SELECT pg_get_serial_sequence(format('%I.%I', table_schema, table_name), column_name) AS name FROM information_schema.columns WHERE table_schema = 'public' AND pg_get_serial_sequence(format('%I.%I', table_schema, table_name), column_name) IS NOT NULL
          LOOP PERFORM setval(s.name, 1000000); END LOOP;
        END $$;
        """;
}
