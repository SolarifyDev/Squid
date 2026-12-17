using DbUp;
using DbUp.ScriptProviders;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Settings.System;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Deployments.Runbooks;

public class RunbookUpgradeMigrationTests
{
    private const string FoundationScript = "20261104_add_runbook_foundation.sql";
    private const string HardeningScript = "20261202_harden_runbook_run.sql";
    private const string RequestRecordScript = "20261209_record_runbook_run_requests.sql";

    private static readonly HashSet<string> RunbookMigrationScripts = new(StringComparer.OrdinalIgnoreCase)
    {
        "20261104_add_runbook_foundation.sql",
        "20261120_add_runbook_publication.sql",
        "20261123_add_runbook_run.sql",
        "20261128_index_active_runbook_tasks.sql",
        "20261202_harden_runbook_run.sql",
        "20261208_add_runbook_retention_policy.sql",
        "20261209_record_runbook_run_requests.sql",
        "20261217_add_runbook_query_indexes.sql"
    };

    [Fact]
    public async Task Upgrade_FromMainBaselineWithExistingData_PreservesProjectsProcessesDeploymentsAndCheckpoints()
    {
        var configuration = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json").Build();
        var database = $"squid_it_runbook_main_upgrade_{Guid.NewGuid():N}";
        var connectionString = new NpgsqlConnectionStringBuilder(new SquidConnectionString(configuration).Value)
        {
            Database = database,
            Pooling = false
        }.ConnectionString;

        EnsureDatabase.For.PostgresqlDatabase(connectionString);
        try
        {
            UpgradeMainBaselineWithoutRunbookScripts(connectionString);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, SeedMainBaselineSchema);

            new DbUpRunner(connectionString).Run();

            (await ReadAsync(connection, "SELECT process_kind FROM deployment_process WHERE id = 11")).ShouldBe(0);
            (await ReadAsync(connection, "SELECT owner_id FROM deployment_process WHERE id = 11")).ShouldBe(DBNull.Value);
            (await ReadAsync(connection, "SELECT concurrency_tag FROM server_task WHERE id = 102")).ShouldBe("deployment:10:env-42");
            (await ReadAsync(connection, "SELECT deployment_id FROM deployment_execution_checkpoint WHERE server_task_id = 102")).ShouldBe(30);
            (await ReadAsync(connection, "SELECT last_completed_batch_index FROM deployment_execution_checkpoint WHERE server_task_id = 102")).ShouldBe(3);
            (await ReadAsync(connection, CheckpointNullability)).ShouldBe("YES");
        }
        finally
        {
            ThrowawayDatabase.Drop(connectionString, database);
        }
    }

    [Fact]
    public async Task Upgrade_BackfillsPendingRunsAndPreservesExistingDeploymentCheckpoints()
    {
        var configuration = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json").Build();
        var database = $"squid_it_runbook_upgrade_{Guid.NewGuid():N}";
        var connectionString = new NpgsqlConnectionStringBuilder(new SquidConnectionString(configuration).Value)
        {
            Database = database,
            Pooling = false
        }.ConnectionString;

        EnsureDatabase.For.PostgresqlDatabase(connectionString);
        try
        {
            UpgradeToBefore(connectionString, HardeningScript);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, SeedPreviousSchema);
            (await ReadAsync(connection, "SELECT concurrency_tag FROM server_task WHERE id = 101")).ShouldBe(DBNull.Value);
            (await ReadAsync(connection, CheckpointNullability)).ShouldBe("NO");

            UpgradeToBefore(connectionString, RequestRecordScript);

            (await ReadAsync(connection, "SELECT concurrency_tag FROM server_task WHERE id = 101")).ShouldBe("runbook:21:env-42");
            (await ReadAsync(connection, "SELECT concurrency_tag FROM server_task WHERE id = 102")).ShouldBe("deployment:10:env-42");
            (await ReadAsync(connection, "SELECT deployment_id FROM deployment_execution_checkpoint WHERE server_task_id = 102")).ShouldBe(30);
            (await ReadAsync(connection, "SELECT last_completed_batch_index FROM deployment_execution_checkpoint WHERE server_task_id = 102")).ShouldBe(3);
            (await ReadAsync(connection, "SELECT snapshot_id FROM runbook_run WHERE server_task_id = 101")).ShouldBe(22);
            (await ReadAsync(connection, "SELECT published_snapshot_id FROM runbook WHERE id = 21")).ShouldBe(22);
            (await ReadAsync(connection, "SELECT run_retention_policy FROM runbook WHERE id = 21")).ShouldBe(DBNull.Value);
            (await ReadAsync(connection, "SELECT default_runbook_run_retention_policy FROM space WHERE id = 1")).ShouldBe(DBNull.Value);
            (await ReadAsync(connection, "SELECT idempotency_key FROM runbook_run WHERE server_task_id = 101")).ShouldBe(DBNull.Value);
            (await ReadAsync(connection, "SELECT cardinality(allowed_environment_ids) FROM runbook WHERE id = 21")).ShouldBe(0);
            (await ReadAsync(connection, CheckpointNullability)).ShouldBe("YES");

            await ExecuteAsync(connection, """
                INSERT INTO deployment_execution_checkpoint (server_task_id, last_completed_batch_index)
                VALUES (101, -1)
                """);
            (await ReadAsync(connection, "SELECT deployment_id FROM deployment_execution_checkpoint WHERE server_task_id = 101"))
                .ShouldBe(DBNull.Value);

            // The now-live Runbook service could have accepted a keyed request before this upgrade.
            await ExecuteAsync(connection, """
                UPDATE runbook_run SET idempotency_key = '27156ba7-5eb4-44d7-834c-71dbca1c00d8'
                WHERE server_task_id = 101;
                """);
            new DbUpRunner(connectionString).Run();
            await ExecuteAsync(connection, """
                DELETE FROM runbook_run WHERE server_task_id = 101;
                """);
            (await ReadAsync(connection, """
                SELECT idempotency_key FROM runbook_run_request WHERE runbook_id = 21 AND initiated_by = 8888
                """)).ShouldBe(Guid.Parse("27156ba7-5eb4-44d7-834c-71dbca1c00d8"));

            var duplicate = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(connection, """
                INSERT INTO runbook_run (runbook_id, snapshot_id, server_task_id, project_id, space_id, environment_id, initiated_by, idempotency_key)
                VALUES (21, 22, 101, 10, 1, 42, 8888, '27156ba7-5eb4-44d7-834c-71dbca1c00d8');
                """));
            duplicate.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
            duplicate.ConstraintName.ShouldBe("pk_runbook_run_request");
        }
        finally
        {
            ThrowawayDatabase.Drop(connectionString, database);
        }
    }

    private static void UpgradeMainBaselineWithoutRunbookScripts(string connectionString)
    {
        var upgrade = DeployChanges.To.PostgresqlDatabase(connectionString)
            .WithScriptsFromFileSystem(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder),
                new FileSystemScriptOptions
                {
                    IncludeSubDirectories = true,
                    Filter = file => !RunbookMigrationScripts.Contains(Path.GetFileName(file))
                })
            .WithTransaction()
            .Build()
            .PerformUpgrade();
        if (!upgrade.Successful) throw upgrade.Error;
    }

    private static void UpgradeToBefore(string connectionString, string script)
    {
        var upgrade = DeployChanges.To.PostgresqlDatabase(connectionString)
            .WithScriptsFromFileSystem(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder),
                new FileSystemScriptOptions
                {
                    IncludeSubDirectories = true,
                    Filter = file => string.CompareOrdinal(Path.GetFileName(file), script) < 0
                })
            .WithTransaction()
            .Build()
            .PerformUpgrade();
        if (!upgrade.Successful) throw upgrade.Error;
    }

    private static async Task<object> ReadAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private const string CheckpointNullability = """
        SELECT is_nullable FROM information_schema.columns
        WHERE table_schema = current_schema()
          AND table_name = 'deployment_execution_checkpoint'
          AND column_name = 'deployment_id'
        """;

    private const string SeedMainBaselineSchema = """
        INSERT INTO space (id, name, slug, is_default, "json", task_queue_stopped, last_modified_date)
        VALUES (1, 'Existing space', 'existing-space', true, '{}', false, now());
        INSERT INTO deployment_process (id, space_id, project_id)
        VALUES (11, 1, 10);
        INSERT INTO variable_set (id, space_id, owner_type, owner_id)
        VALUES (13, 1, 1, 10);
        INSERT INTO project (id, name, slug, is_disabled, variable_set_id, deployment_process_id, project_group_id,
            lifecycle_id, auto_create_release, "json", included_library_variable_set_ids, discrete_channel_release, space_id)
        VALUES (10, 'Existing project', 'existing-project', false, 13, 11, 1, 1, false, '', '[]', false, 1);
        INSERT INTO environment (id, name, slug, space_id, last_modified_date)
        VALUES (42, 'Existing environment', 'existing-environment', 1, now());
        INSERT INTO server_task (id, name, description, queue_time, concurrency_tag, state, has_warnings_or_errors,
            project_id, environment_id, duration_seconds, space_id, server_task_type)
        VALUES (102, 'Deploy', 'Started before upgrade', now(), 'deployment:10:env-42', 'Executing', false, 10, 42, 0, 1, 'Deploy');
        INSERT INTO deployment (id, name, task_id, space_id, channel_id, project_id, release_id,
            environment_id, machine_id, "json", deployed_by, deployed_to_machine_ids, created_date)
        VALUES (30, 'Existing deployment', 102, 1, 1, 10, 1, 42, 0, '', 8888, '[]', now());
        INSERT INTO deployment_execution_checkpoint (server_task_id, deployment_id, last_completed_batch_index)
        VALUES (102, 30, 3);
        """;

    private const string SeedPreviousSchema = """
        INSERT INTO space (id, name, slug, is_default, "json", task_queue_stopped, last_modified_date)
        VALUES (1, 'Existing space', 'existing-space', true, '{}', false, now());
        INSERT INTO deployment_process (id, space_id, project_id, process_kind, owner_id)
        VALUES (11, 1, 10, 0, NULL), (12, 1, 10, 1, 21);
        INSERT INTO variable_set (id, space_id, owner_type, owner_id)
        VALUES (13, 1, 1, 10), (14, 1, 4, 21);
        INSERT INTO project (id, name, slug, is_disabled, variable_set_id, deployment_process_id, project_group_id,
            lifecycle_id, auto_create_release, "json", included_library_variable_set_ids, discrete_channel_release, space_id)
        VALUES (10, 'Existing project', 'existing-project', false, 13, 11, 1, 1, false, '', '[]', false, 1);
        INSERT INTO environment (id, name, slug, space_id, last_modified_date)
        VALUES (42, 'Existing environment', 'existing-environment', 1, now());
        INSERT INTO server_task (id, name, description, queue_time, concurrency_tag, state, has_warnings_or_errors,
            project_id, environment_id, duration_seconds, space_id, server_task_type)
        VALUES (101, 'Run Runbook', 'Queued before upgrade', now(), NULL, 'Pending', false, 10, 42, 0, 1, 'Runbook'),
            (102, 'Deploy', 'Started before upgrade', now(), 'deployment:10:env-42', 'Executing', false, 10, 42, 0, 1, 'Deploy');
        INSERT INTO deployment (id, name, task_id, space_id, channel_id, project_id, release_id,
            environment_id, machine_id, "json", deployed_by, deployed_to_machine_ids, created_date)
        VALUES (30, 'Existing deployment', 102, 1, 1, 10, 1, 42, 0, '', 8888, '[]', now());
        INSERT INTO deployment_execution_checkpoint (server_task_id, deployment_id, last_completed_batch_index)
        VALUES (102, 30, 3);
        INSERT INTO runbook (id, project_id, space_id, name, process_id, variable_set_id)
        VALUES (21, 10, 1, 'Existing Runbook', 12, 14);
        INSERT INTO runbook_snapshot (id, runbook_id, version, published_at, published_by, snapshot_data, content_hash, uncompressed_size)
        VALUES (22, 21, 1, now(), 8888, '\x', 'existing-snapshot', 0);
        UPDATE runbook SET published_snapshot_id = 22 WHERE id = 21;
        INSERT INTO runbook_run (runbook_id, snapshot_id, server_task_id, project_id, space_id, environment_id, initiated_by)
        VALUES (21, 22, 101, 10, 1, 42, 8888);
        """;
}
